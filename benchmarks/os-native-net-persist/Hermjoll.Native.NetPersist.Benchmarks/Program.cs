using System.Diagnostics;
using System.Net;
using Hermjoll.Benchmarks.Harness;
using Hermjoll.FlipRelay;
using Hermjoll.Native.Network;
using Hermjoll.Native.Persistence;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;

namespace Hermjoll.Native.NetPersist.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new NativeHjobDiskCommitScalingBenchmark(),
            new NativeFlipActorSendBspScalingBenchmark(),
            new NativeCheckpointRecoveryScalingBenchmark(),
            new NativeFlipWanNatRelayScalingBenchmark(),
            new HeadlessFlipRelayThroughputScalingBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x native persistence/network scaling benchmarks exceeded their ceiling.");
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

    private static uint FindStructTagId(LaeradrContainer container, string methodTemplateName)
    {
        var idx = FindTemplate(container, methodTemplateName);
        var tpl = container.Templates[(int)idx];
        foreach (var node in tpl.Nodes)
        {
            if (node.Kind == NodeKind.Tag)
            {
                return (uint)node.Payload;
            }
        }

        throw new InvalidOperationException($"Struct TAG node not found in template '{methodTemplateName}'.");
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

    private static int BuildBufferCapArg(ChipSimulator sim, uint bufferCapTag, BufferCap cap, ushort tileId = 0)
    {
        var tile = sim.GetTile(tileId);
        var rawCap = sim.CreateBufferCapability(tileId, cap.BufferId, cap.Generation, cap.Permissions);
        var payload = PackTuple(tile, [rawCap, tile.AllocateImmU32Node((uint)cap.ByteLength)]);
        var tag = tile.AllocateTagNode(bufferCapTag);
        tile.LinkPorts(PortValue.FromSlot(tag, PortSlot.Aux0), PortValue.FromSlot(payload, PortSlot.Principal));
        return tag;
    }

    /// <summary>
    /// Scales native Verdandi <c>"HJOB"</c> v1 framing/verification + <c>S3-FIFO</c> cache admission/eviction
    /// + live <see cref="DiskEdgeActor"/> sector write/read/flush barrier from 1x to 8x on <see cref="ChipSimulator"/>.
    /// </summary>
    private sealed class NativeHjobDiskCommitScalingBenchmark : IScalingBenchmark
    {
        private sealed class BenchState : IDisposable
        {
            public required ChipSimulator Sim { get; init; }
            public required PeripheralBus Bus { get; init; }
            public required DiskEdgeActor Disk { get; init; }
            public required CapabilityToken DiskCap { get; init; }
            public required BufferCap SectorBuf { get; init; }
            public required BufferCap HashInBuf { get; init; }
            public required uint BufCapTag { get; init; }
            public required uint BenchTplIdx { get; init; }
            public required byte[] WriteReq { get; init; }
            public required byte[] ReadReq { get; init; }

            public void Dispose() => Disk.Dispose();
        }

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import std/io as io
                import persist/hjob_store as hjob
                import persist/s3fifo_cache as s3

                func BenchHjobAndS3Fifo
                    sector_buf : mut io.BufferCap
                    hash_in_buf : mut io.BufferCap
                    rounds : i32
                yields u64
                    let cache = s3.NewS3FifoCache(max_total_bytes = 6144u32, max_small_bytes = 2048u32, ghost_cap = 8)
                    let (_, _, _) = cache.Insert(key = 100u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = true, is_dirty = false)
                    // Pre-fill Small queue to steady state so every measured round exercises identical HJOB + S3-FIFO eviction work.
                    let (_, _, _) = cache.Insert(key = 201u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = false, is_dirty = false)
                    let (_, _, _) = cache.Insert(key = 202u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = false, is_dirty = false)
                    var acc : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let hdr = hjob.MakeHjobHeader(
                            kind = hjob.KindRawLeaf(),
                            flags = 0u8,
                            child_count = 0u32,
                            payload_len = 128u32,
                            logical_size = 128u64,
                            schema_tag = 1u32)
                        let seed = 0x1000u64.AddWrap(other = i.ToU64())
                        let (st_stage, env_len, hash_len) = hjob.StageHjobEnvelopeForHashAndDisk(
                            sector_buf = borrow! sector_buf,
                            hash_in_buf = borrow! hash_in_buf,
                            hdr = hdr,
                            child0 = hjob.ZeroHash256(),
                            has_child0 = false,
                            payload_seed = seed)
                        let (st_dec, dec_hdr) = hjob.DecodeHjobHeaderFromBuffer(buf = borrow! sector_buf, offset = 0u32)
                        let (st_ins, _, _) = cache.Insert(
                            key = seed,
                            byte_len = 1024u32,
                            kind = 1u8,
                            tier = s3.TierT2Disk(),
                            is_pinned = false,
                            is_dirty = false)
                        if (st_stage != 0u16) or ((st_dec != 0u16) or (st_ins != 0u16)) then
                            let _ = sector_buf.Release()
                            let _ = hash_in_buf.Release()
                            ret 0xFFFF_FFFF_FFFF_FFFFu64
                        end
                        if (dec_hdr.payload_len != 128u32) or ((env_len != 160u32) or (hash_len != 176u32)) then
                            let _ = sector_buf.Release()
                            let _ = hash_in_buf.Release()
                            ret 0xFFFF_FFFF_FFFF_FFFEu64
                        end
                        acc = acc.AddWrap(other = env_len.ToU64())
                        i = i + 1
                    end
                    let pinned_alive = cache.Contains(key = 100u64)
                    let _ = sector_buf.Release()
                    let _ = hash_in_buf.Release()
                    if not pinned_alive then
                        ret 0xFFFF_FFFF_FFFF_FFFDu64
                    end
                    ret acc
                end

                func Main yields u16 ret 0u16 end
                """;

            var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(
                driver,
                driverNamespace: "hjob_bench",
                extraRootTemplates: ["Main", "BenchHjobAndS3Fifo", "BufferCap__Release"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-hjob-disk-commit",
            BaseSize: 2,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 10_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            var bus = new PeripheralBus(sim);
            var disk = new DiskEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, blockCount: 64);
            var diskDesc = bus.AttachPeripheral(disk);
            if (!CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, diskDesc.DeviceId).PayloadBytes.Span, out var diskCap))
            {
                throw new InvalidOperationException("Failed to claim DiskEdgeActor.");
            }

            if (!BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var sectorBuf)
                || !bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var hashInBuf, out _))
            {
                throw new InvalidOperationException("Failed to allocate benchmark DMA buffers.");
            }

            return new BenchState
            {
                Sim = sim,
                Bus = bus,
                Disk = disk,
                DiskCap = diskCap,
                SectorBuf = sectorBuf,
                HashInBuf = hashInBuf,
                BufCapTag = FindStructTagId(container, "BufferCap__Release"),
                BenchTplIdx = FindTemplate(container, "BenchHjobAndS3Fifo"),
                WriteReq = new DiskBlockIoRequest(sectorBuf, 4, 1).Encode(),
                ReadReq = new DiskBlockIoRequest(sectorBuf, 4, 1).Encode(),
            };
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var tile0 = s.Sim.GetTile(0);
            tile0.ResetTileGraph();
            var args = PackTuple(tile0, [
                BuildBufferCapArg(s.Sim, s.BufCapTag, s.SectorBuf),
                BuildBufferCapArg(s.Sim, s.BufCapTag, s.HashInBuf),
                tile0.AllocateImmU32Node((uint)size),
            ]);
            tile0.LoadTemplateWithRoots(s.BenchTplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

            var res = s.Sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("Native HJOB disk benchmark did not reach normal form.");
            }

            var acc = s.Sim.ReadRootValue(0).AsU64();
            var expected = (ulong)size * 160UL;
            if (acc != expected)
            {
                throw new InvalidOperationException($"Native HJOB benchmark checksum mismatch: expected {expected}, got {acc}.");
            }

            // Issue live DiskEdgeActor sector writes + FlushBarrier + read-back verification proportional to size.
            for (var i = 0; i < size; i++)
            {
                if (!s.Bus.Send(s.DiskCap, DiskCommandIds.WriteBlocks, payload: s.WriteReq).Succeeded
                    || !s.Bus.Send(s.DiskCap, DiskCommandIds.FlushBarrier).Succeeded
                    || !s.Bus.Send(s.DiskCap, DiskCommandIds.ReadBlocks, payload: s.ReadReq).Succeeded)
                {
                    throw new InvalidOperationException("DiskEdgeActor commit barrier failed during benchmark.");
                }
            }

            return (long)acc + (long)res.TotalInteractions + (long)s.Disk.FlushGeneration;
        }
    }

    /// <summary>
    /// Scales native Verdandi <c>FLIP</c> <c>ActorSend</c> framing, AEAD seal/open DMA staging, replay-window validation,
    /// causal delivery, and live <see cref="CryptoEdgeActor"/> ChaCha20-Poly1305 AEAD sealing/opening running
    /// concurrently across 4 active tiles on the <c>8x8</c> <see cref="ChipProfileKind.DesktopNative"/> BSP mesh.
    /// </summary>
    private sealed class NativeFlipActorSendBspScalingBenchmark : IScalingBenchmark
    {
        private sealed record BspFlipState(
            ChipSimulator Sim,
            PeripheralBus Bus,
            CapabilityToken CryptoCap,
            uint BufCapTag,
            uint BenchTplIdx,
            int ActiveTiles,
            BufferCap[] PlainBufs,
            BufferCap[] CryptoInBufs,
            BufferCap CryptoOutBuf,
            byte[] SealEnvelope);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import std/io as io
                import persist/hjob_store as hjob
                import net/flip_codec as codec
                import net/flip_router as router

                func BenchFlipActorSend
                    plain_buf : mut io.BufferCap
                    crypto_in_buf : mut io.BufferCap
                    rounds : i32
                yields u64
                    let tbl = router.NewFlipPeerTable()
                    let peer_node = hjob.Hash256 with w0 = 0xCC03u64, w1 = 0xDD04u64, w2 = 1u64, w3 = 2u64 end
                    let key = hjob.Hash256 with
                        w0 = 0x1122_3344_5566_7788u64
                        w1 = 0x99AA_BBCC_DDEE_FF00u64
                        w2 = 0x0102_0304_0506_0708u64
                        w3 = 0xA5A5_5A5A_F0F0_0F0Fu64
                    end
                    let rx_key = hjob.Hash256 with
                        w0 = 0x8877_6655_4433_2211u64
                        w1 = 0x00FF_EEDD_CCBB_AA99u64
                        w2 = 0x0807_0605_0403_0201u64
                        w3 = 0x0F0F_F0F0_5A5A_A5A5u64
                    end
                    let beacon = codec.Hdp2Beacon with
                        node_id = peer_node
                        hw_addr = 0x0200_0000_0002u64
                        boot_count = 1u64
                        udp_port = 9443u16
                        capabilities = 7u32
                    end
                    let (st_disc, pidx, _) = tbl.IngestHdp2Beacon(beacon = beacon)
                    let st_hs = tbl.BeginClientHandshake(peer_idx = pidx, local_session_id = 0x5E55_0001u64)
                    let st_est = tbl.CompleteClientHandshake(
                        peer_idx = pidx,
                        remote_session_id = 0x5E55_0002u64,
                        sig_verified = true,
                        tx_key = key,
                        rx_key = rx_key)
                    if (st_disc != 0u16) or ((st_hs != 0u16) or (st_est != 0u16)) then
                        let _ = plain_buf.Release()
                        let _ = crypto_in_buf.Release()
                        ret 0xFFFF_FFFF_FFFF_FFFFu64
                    end

                    var acc : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let (st_tx, pkt_seq, causal_seq, sess) = tbl.NextOutboundSessionSeq(peer_idx = pidx, allocate_causal = true)
                        let msg = codec.ActorSendFrame with
                            dst_flip_addr = 200u64
                            src_flip_addr = 100u64
                            causal_seq = causal_seq
                            reply_token = 0xCAFEu64
                            body_len = 8u32
                            body_word0 = 0x1234_5678u64.AddWrap(other = causal_seq)
                        end
                        let pt_len = codec.EncodeActorSendPlaintextToBuffer(
                            buf = borrow! plain_buf,
                            offset = 0u32,
                            msg = msg)
                        let hdr = codec.FlipWireHeader with
                            packet_kind = codec.PktSessionData()
                            flags = codec.FlagEncrypted()
                            hop_limit = 64u8
                            session_id = sess
                            packet_seq = pkt_seq
                            payload_len = pt_len.ToU16()
                            src_hint_lo = 0xAA01u32
                            src_hint_hi = 0xBB02u16
                        end
                        let (st_seal, seal_len) = codec.BuildChaChaSealInputBuffer(
                            crypto_in_buf = borrow! crypto_in_buf,
                            key = key,
                            hdr = hdr,
                            plaintext_buf = borrow! plain_buf,
                            pt_offset = 0u32,
                            pt_len = pt_len)
                        let (st_dec, dec_msg) = codec.DecodeActorSendPlaintextFromBuffer(
                            buf = borrow! plain_buf,
                            offset = 0u32)
                        let st_rep = tbl.CommitReplayWindow(peer_idx = pidx, packet_seq = pkt_seq)
                        let (st_cau, delivered, _) = tbl.RecordCausalActorSend(peer_idx = pidx, causal_seq = dec_msg.causal_seq)
                        if ((st_tx != 0u16) or (pt_len != 48u32)) or (((st_seal != 0u16) or (st_dec != 0u16)) or ((st_rep != 0u16) or ((st_cau != 0u16) or (seal_len != (84u32 + pt_len))))) then
                            let _ = plain_buf.Release()
                            let _ = crypto_in_buf.Release()
                            ret 0xFFFF_FFFF_FFFF_FFFEu64
                        end
                        acc = acc.AddWrap(other = delivered.ToU64())
                        i = i + 1
                    end

                    let _ = plain_buf.Release()
                    let _ = crypto_in_buf.Release()
                    ret acc
                end

                func Main yields u16 ret 0u16 end
                """;

            var linked = NativeNetworkCatalog.CompileAndLinkWithNetwork(
                driver,
                driverNamespace: "flip_bench",
                extraRootTemplates: ["Main", "BenchFlipActorSend", "BufferCap__Release"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-flip-actorsend-bsp",
            BaseSize: 2,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            const int activeTiles = 4;
            var container = CompiledContainer.Value;
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 10_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            var bus = new PeripheralBus(sim);
            var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers);
            var cryptoDesc = bus.AttachPeripheral(crypto);
            if (!CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryptoDesc.DeviceId).PayloadBytes.Span, out var cryptoCap))
            {
                throw new InvalidOperationException("Failed to claim CryptoEdgeActor.");
            }

            var plainBufs = new BufferCap[activeTiles];
            var cryptoInBufs = new BufferCap[activeTiles];
            for (var t = 0; t < activeTiles; t++)
            {
                if (!bus.Buffers.TryAllocate(0, 256, CapPermissions.Read | CapPermissions.Write, 65536, out plainBufs[t], out _)
                    || !BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 512).PayloadBytes.Span, out cryptoInBufs[t]))
                {
                    throw new InvalidOperationException("Failed to allocate per-tile FLIP buffers.");
                }
            }

            if (!BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 512).PayloadBytes.Span, out var cryptoOutBuf))
            {
                throw new InvalidOperationException("Failed to allocate CryptoEdgeActor DMA output buffer.");
            }

            // EncodeActorSendPlaintextToBuffer writes 48 bytes; BuildChaChaSealInputBuffer writes 84 + 48 = 132 bytes.
            const uint sealInLen = 84u + 48u;
            var sealEnv = new CryptoDmaEnvelope(cryptoInBufs[0], 0, sealInLen, cryptoOutBuf, 0, 128).Encode();

            return new BspFlipState(
                sim,
                bus,
                cryptoCap,
                FindStructTagId(container, "BufferCap__Release"),
                FindTemplate(container, "BenchFlipActorSend"),
                activeTiles,
                plainBufs,
                cryptoInBufs,
                cryptoOutBuf,
                sealEnv);
        }

        public long Run(int size, object? state)
        {
            var s = (BspFlipState)state!;
            for (ushort t = 0; t < s.ActiveTiles; t++)
            {
                var tile = s.Sim.GetTile(t);
                tile.ResetTileGraph();
                var args = PackTuple(tile, [
                    BuildBufferCapArg(s.Sim, s.BufCapTag, s.PlainBufs[t], tileId: t),
                    BuildBufferCapArg(s.Sim, s.BufCapTag, s.CryptoInBufs[t], tileId: t),
                    tile.AllocateImmU32Node((uint)size),
                ]);
                tile.LoadTemplateWithRoots(s.BenchTplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
            }

            var res = s.Sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("Native 8x8 BSP FLIP benchmark did not reach normal form.");
            }

            long checksum = (long)res.TotalInteractions;
            for (ushort t = 0; t < s.ActiveTiles; t++)
            {
                var val = s.Sim.ReadRootValue(0, tileId: t).AsU64();
                if (val != (ulong)size)
                {
                    throw new InvalidOperationException($"Native FLIP BSP tile {t} delivered {val}, expected {size}.");
                }

                checksum += (long)val;
            }

            // Exercise real CryptoEdgeActor ChaCha20-Poly1305 Seal directly on tile 0's native-staged DMA buffer!
            for (var i = 0; i < size; i++)
            {
                var sealedResp = s.Bus.Send(s.CryptoCap, CryptoCommandIds.ChaCha20Poly1305Seal, CryptoDispatchMode.DmaBuffers, s.SealEnvelope);
                if (!sealedResp.Succeeded)
                {
                    throw new InvalidOperationException($"CryptoEdgeActor ChaCha20-Poly1305 Seal failed: 0x{sealedResp.ErrorCode:X4}.");
                }

                checksum += 64L;
            }

            return checksum;
        }
    }

    /// <summary>
    /// Scales native Verdandi <c>"HCHK"</c> + <c>"HGAL"</c> framing, bounded <c>DeltaJournal</c> crash replay,
    /// non-destructive Undo, and offline <c>ForkConflict</c> deterministic merge resolution from 1x to 8x
    /// on <see cref="ChipSimulator"/>.
    /// </summary>
    private sealed class NativeCheckpointRecoveryScalingBenchmark : IScalingBenchmark
    {
        private sealed record ChkBenchState(
            ChipSimulator Sim,
            uint BufCapTag,
            uint BenchTplIdx,
            BufferCap ChkBuf,
            BufferCap GalBuf,
            BufferCap JrnBuf);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import std/io as io
                import persist/hjob_store as hjob
                import persist/checkpoint as chk

                func BenchCheckpointRecovery
                    chk_buf : mut io.BufferCap
                    gal_buf : mut io.BufferCap
                    jrn_buf : mut io.BufferCap
                    rounds : i32
                yields u64
                    var acc : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let base_h = hjob.MakeHash256(w0 = 0x1000u64.AddWrap(other = i.ToU64()), w1 = 2u64, w2 = 3u64, w3 = 4u64)
                        let snap = chk.CheckpointSnapshot with
                            magic = chk.HchkMagic()
                            version = 1u16
                            flags = chk.HchkFlagCausalBarrier()
                            compartment_id = 7u64
                            checkpoint_seq = 1u64
                            clock_ticks = 99000u64
                            prev_checkpoint_hash = base_h
                            code_bundle_hash = base_h
                            region_table_root = base_h
                            cap_table_root = base_h
                            delta_log_anchor_seq = 1u64
                            region_count = 8u32
                            dirty_region_count = 2u32
                        end
                        let st_ce = chk.EncodeHchkToBuffer(buf = borrow! chk_buf, offset = 0u32, chk = snap)
                        let (st_cd, _) = chk.DecodeHchkFromBuffer(buf = borrow! chk_buf, offset = 0u32)

                        var comp_ids = mut [0u64; 8]
                        var orders = mut [0u32; 8]
                        var pins = mut [0u8; 8]
                        comp_ids[0] = 101u64
                        comp_ids[1] = 202u64
                        orders[0] = 0u32
                        orders[1] = 1u32
                        pins[0] = 1u8
                        let gal = chk.GallerySnapshot with
                            version = 1u16
                            flags = 0u16
                            slot_count = 2u32
                            yaw_milli = -150
                            y_pan_milli = 45
                            fov_milli = 65000
                            slot_comp_ids = comp_ids
                            slot_order = orders
                            slot_pinned = pins
                        end
                        let st_ge = chk.EncodeHgalToBuffer(buf = borrow! gal_buf, offset = 0u32, gal = gal)
                        let (st_gd, dec_gal) = chk.DecodeHgalFromBuffer(buf = borrow! gal_buf, offset = 0u32)

                        let st_j0 = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 0u32, compartment_id = 7u64, log_seq = 1u64, event_val = 10u32)
                        let st_j1 = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 1u32, compartment_id = 7u64, log_seq = 2u64, event_val = 20u32)
                        let st_j2 = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 2u32, compartment_id = 7u64, log_seq = 3u64, event_val = 30u32)
                        let st_j3 = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 3u32, compartment_id = 7u64, log_seq = 4u64, event_val = 40u32)
                        // Inject torn record on slot 3 (power loss mid-write).
                        let b3 = jrn_buf.LoadU8(offset = (3u32 * 32u32) + 24u32)
                        let w_torn = jrn_buf.StoreU8(offset = (3u32 * 32u32) + 24u32, value = b3.BitXor(other = 0x55u8))
                        var replayed : u32 = 0u32
                        var torn : u32 = 0u32
                        if w_torn == 0u64 then
                            let (rp, _, _, tc) = chk.ReplayDeltaJournalFromBuffer(buf = borrow! jrn_buf, max_slots = 4u32, anchor_seq = 1u64)
                            replayed = rp
                            torn = tc
                        end

                        let tl = chk.NewSignedRootTimeline()
                        let (_, _) = tl.CommitLocalRevision(new_root_hash = base_h, state_hash_w0 = 0x100u64, delta_anchor_seq = 1u64)
                        let head_a = hjob.MakeHash256(w0 = 0xAA02u64, w1 = 2u64, w2 = 0u64, w3 = 0u64)
                        let head_b = hjob.MakeHash256(w0 = 0xBB02u64, w1 = 2u64, w2 = 0u64, w3 = 0u64)
                        let (_, _) = tl.CommitLocalRevision(new_root_hash = head_a, state_hash_w0 = 0xAA01u64, delta_anchor_seq = 2u64)
                        let st_fork = tl.IngestRemoteSignedRoot(
                            remote_seq = 2u64,
                            remote_root_hash = head_b,
                            remote_parent_hash = base_h,
                            remote_state_w0 = 0xBB02u64,
                            sig_verified = true)
                        let merge_h = hjob.MakeHash256(w0 = 0xCC03u64, w1 = 3u64, w2 = 0u64, w3 = 0u64)
                        let (st_merge, _, merged_state) = tl.ResolveForkMerge(merged_root_hash = merge_h)

                        let j_st = ((st_j0.BitOr(other = st_j1)).BitOr(other = st_j2)).BitOr(other = st_j3)
                        if ((st_ce != 0u16) or (st_cd != 0u16)) or (((st_ge != 0u16) or (st_gd != 0u16)) or (j_st != 0u16)) then
                            let _ = chk_buf.Release()
                            let _ = gal_buf.Release()
                            let _ = jrn_buf.Release()
                            ret 0xFFFF_FFFF_FFFF_FFFFu64
                        end
                        if ((st_fork != 0x82C4u16) or (st_merge != 0u16)) or ((replayed != 2u32) or ((torn != 1u32) or ((dec_gal.slot_count != 2u32) or (merged_state == 0u64)))) then
                            let _ = chk_buf.Release()
                            let _ = gal_buf.Release()
                            let _ = jrn_buf.Release()
                            ret 0xFFFF_FFFF_FFFF_FFFEu64
                        end

                        acc = acc.AddWrap(other = replayed.ToU64().AddWrap(other = torn.ToU64()))
                        i = i + 1
                    end

                    let _ = chk_buf.Release()
                    let _ = gal_buf.Release()
                    let _ = jrn_buf.Release()
                    ret acc
                end

                func Main yields u16 ret 0u16 end
                """;

            var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(
                driver,
                driverNamespace: "chk_bench",
                extraRootTemplates: ["Main", "BenchCheckpointRecovery", "BufferCap__Release"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-checkpoint-recovery",
            BaseSize: 1,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 10_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            var bus = new PeripheralBus(sim);
            if (!bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var chkBuf, out _)
                || !bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var galBuf, out _)
                || !bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var jrnBuf, out _))
            {
                throw new InvalidOperationException("Failed to allocate checkpoint benchmark buffers.");
            }

            return new ChkBenchState(
                sim,
                FindStructTagId(container, "BufferCap__Release"),
                FindTemplate(container, "BenchCheckpointRecovery"),
                chkBuf,
                galBuf,
                jrnBuf);
        }

        public long Run(int size, object? state)
        {
            var s = (ChkBenchState)state!;
            var tile0 = s.Sim.GetTile(0);
            tile0.ResetTileGraph();
            var args = PackTuple(tile0, [
                BuildBufferCapArg(s.Sim, s.BufCapTag, s.ChkBuf),
                BuildBufferCapArg(s.Sim, s.BufCapTag, s.GalBuf),
                BuildBufferCapArg(s.Sim, s.BufCapTag, s.JrnBuf),
                tile0.AllocateImmU32Node((uint)size),
            ]);
            tile0.LoadTemplateWithRoots(s.BenchTplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

            var res = s.Sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("Native checkpoint recovery benchmark did not reach normal form.");
            }

            var acc = s.Sim.ReadRootValue(0).AsU64();
            var expected = (ulong)size * 3UL; // replayed(2) + torn(1) per round!
            if (acc != expected)
            {
                throw new InvalidOperationException($"Native checkpoint benchmark checksum mismatch: expected {expected}, got {acc}.");
            }

            return (long)acc + (long)res.TotalInteractions;
        }
    }

    /// <summary>
    /// Scales native Verdandi <c>EndpointObserve</c>, <c>RelayForward</c> (<c>hop_limit</c> decrement + <c>hop_limit == 0</c> drop),
    /// and authenticated <c>HolePunchProbe</c> direct-path promotion on <c>8x8</c> BSP <see cref="ChipSimulator"/> from 1x to 8x.
    /// </summary>
    private sealed class NativeFlipWanNatRelayScalingBenchmark : IScalingBenchmark
    {
        private sealed record NatBenchState(
            ChipSimulator Sim,
            uint BufCapTag,
            uint BenchTplIdx,
            BufferCap EnvBuf,
            BufferCap OpaqueBuf);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import std/io as io
                import persist/hjob_store as hjob
                import net/flip_codec as codec
                import net/flip_router as router

                func BenchWanNatRelay
                    env_buf : mut io.BufferCap
                    op_buf : mut io.BufferCap
                    rounds : i32
                yields u64
                    let tbl = router.NewFlipPeerTable()
                    let nid_a = hjob.MakeHash256(w0 = 0xAA01u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                    let nid_b = hjob.MakeHash256(w0 = 0xBB02u64, w1 = 4u64, w2 = 5u64, w3 = 6u64)
                    let (_, pa, _) = tbl.IngestHdp2Beacon(beacon = codec.Hdp2Beacon with node_id = nid_a, boot_count = 1u64, udp_port = 4318u16, capabilities = 3u32, hw_addr = 0xA001u64 end)
                    let (_, pb, _) = tbl.IngestHdp2Beacon(beacon = codec.Hdp2Beacon with node_id = nid_b, boot_count = 1u64, udp_port = 4319u16, capabilities = 3u32, hw_addr = 0xB002u64 end)
                    let k1 = hjob.MakeHash256(w0 = 11u64, w1 = 22u64, w2 = 33u64, w3 = 44u64)
                    let k2 = hjob.MakeHash256(w0 = 55u64, w1 = 66u64, w2 = 77u64, w3 = 88u64)
                    let _ = tbl.AcceptClientHello(peer_idx = pa, local_session_id = 1001u64, remote_session_id = 1002u64, client_boot_count = 1u64, sig_verified = true, tx_key = k1, rx_key = k2)
                    let _ = tbl.AcceptClientHello(peer_idx = pb, local_session_id = 2001u64, remote_session_id = 2002u64, client_boot_count = 1u64, sig_verified = true, tx_key = k2, rx_key = k1)

                    var acc : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let nonce = 0x1000u64.AddWrap(other = i.ToU64())
                        let eo = codec.RelayEnvelope with
                            frame_type = codec.InnerEndpointObserve()
                            target_node_id = nid_a
                            nonce_or_lease = nonce
                            candidate_ipv4 = 0xCB00_7101u32
                            candidate_port = 4318u16
                            hop_limit = 1u8
                            opaque_len = 0u32
                        end
                        let (e1, _) = codec.EncodeRelayEnvelopeToBuffer(buf = borrow! env_buf, offset = 0u32, env = eo, opaque_src_buf = borrow! op_buf, copy_opaque = false)
                        let (d1, dec_eo) = codec.DecodeRelayEnvelopeFromBuffer(buf = borrow! env_buf, offset = 0u32)
                        let r1 = tbl.RecordEndpointObserve(ipv4 = dec_eo.candidate_ipv4, port = dec_eo.candidate_port)

                        let fwd = codec.RelayEnvelope with
                            frame_type = codec.InnerRelayForward()
                            target_node_id = nid_b
                            nonce_or_lease = nonce
                            candidate_ipv4 = 0u32
                            candidate_port = 0u16
                            hop_limit = 1u8
                            opaque_len = 16u32
                        end
                        let (e2, _) = codec.EncodeRelayEnvelopeToBuffer(buf = borrow! env_buf, offset = 0u32, env = fwd, opaque_src_buf = borrow! op_buf, copy_opaque = true)
                        let (d2, dec_fwd) = codec.DecodeRelayEnvelopeFromBuffer(buf = borrow! env_buf, offset = 0u32)
                        let (rt_st, _, nh, _) = tbl.RouteRelayForward(src_peer_idx = pa, env = dec_fwd)

                        let zero_fwd = codec.RelayEnvelope with frame_type = codec.InnerRelayForward(), target_node_id = nid_b, nonce_or_lease = nonce, candidate_ipv4 = 0u32, candidate_port = 0u16, hop_limit = 0u8, opaque_len = 16u32 end
                        let (z_st, _, _, _) = tbl.RouteRelayForward(src_peer_idx = pa, env = zero_fwd)

                        let b_st = tbl.BindRelayPath(target_peer_idx = pa, relay_idx = pb)
                        let i_st = tbl.InitiateHolePunch(target_peer_idx = pa, punch_nonce = nonce)
                        let p_st = tbl.PromoteDirectPath(target_peer_idx = pa, verified_probe_nonce = nonce)

                        let ok_a = ((e1 == 0u16) and (d1 == 0u16)) and ((r1 == 0u16) and ((e2 == 0u16) and (d2 == 0u16)))
                        let ok_b = ((rt_st == 0u16) and (nh == 0u8)) and ((z_st == 0x8305u16) and ((b_st == 0u16) and ((i_st == 0u16) and (p_st == 0u16))))
                        if not (ok_a and ok_b) then
                            let _ = env_buf.Release()
                            let _ = op_buf.Release()
                            ret 0xFFFF_FFFF_FFFF_FFFFu64
                        end
                        acc = acc.AddWrap(other = 1u64)
                        i = i + 1
                    end
                    let _ = env_buf.Release()
                    let _ = op_buf.Release()
                    ret acc
                end

                func Main yields u16 ret 0u16 end
                """;

            var linked = NativeNetworkCatalog.CompileAndLinkWithNetwork(
                driver,
                driverNamespace: "nat_relay_bench",
                extraRootTemplates: ["Main", "BenchWanNatRelay", "BufferCap__Release"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-flip-wan-nat-relay",
            BaseSize: 2,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var sim = new ChipSimulator(
                container,
                SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 10_000_000, enableSpilling: false, validateContainer: false));
            var bus = new PeripheralBus(sim);
            if (!bus.Buffers.TryAllocate(0, 256, CapPermissions.Read | CapPermissions.Write, 65536, out var envBuf, out _)
                || !bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var opBuf, out _))
            {
                throw new InvalidOperationException("Failed to allocate NAT relay benchmark buffers.");
            }

            return new NatBenchState(
                sim,
                FindStructTagId(container, "BufferCap__Release"),
                FindTemplate(container, "BenchWanNatRelay"),
                envBuf,
                opBuf);
        }

        public long Run(int size, object? state)
        {
            var s = (NatBenchState)state!;
            var tile0 = s.Sim.GetTile(0);
            tile0.ResetTileGraph();
            var args = PackTuple(tile0, [
                BuildBufferCapArg(s.Sim, s.BufCapTag, s.EnvBuf),
                BuildBufferCapArg(s.Sim, s.BufCapTag, s.OpaqueBuf),
                tile0.AllocateImmU32Node((uint)size),
            ]);
            tile0.LoadTemplateWithRoots(s.BenchTplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

            var res = s.Sim.RunParallel(maxSteps: 10_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("Native WAN NAT relay benchmark did not reach normal form.");
            }

            var acc = s.Sim.ReadRootValue(0).AsU64();
            if (acc != (ulong)size)
            {
                throw new InvalidOperationException($"Native WAN NAT relay benchmark mismatch: expected {size}, got {acc}.");
            }

            return (long)acc + (long)res.TotalInteractions;
        }
    }

    /// <summary>
    /// Scales headless zero-trust <see cref="FlipRelayServer"/> routing (<c>EndpointObserve</c>, <c>PunchCoordinate</c>,
    /// and opaque <c>RelayForward</c> forwarding across <c>size</c> peers &amp; datagrams) from 1x to 8x.
    /// </summary>
    private sealed class HeadlessFlipRelayThroughputScalingBenchmark : IScalingBenchmark
    {
        private sealed class RelayBenchState : IDisposable
        {
            public required FlipRelayServer Server { get; init; }
            public required IPEndPoint[] PeerEndPoints { get; init; }
            public required byte[][] ObservePackets { get; init; }
            public required byte[][] PunchPackets { get; init; }
            public required byte[][] ForwardPackets { get; init; }

            public void Dispose() => Server.Dispose();
        }

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "headless-flip-relay-routing",
            BaseSize: 256,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var server = new FlipRelayServer(new FlipRelayOptions
            {
                BindAddress = IPAddress.Loopback,
                ListenUdpPort = 0,
                HopLimit = 1,
                MaxPeers = Math.Max(4096, size * 2),
                MaxPeerKbps = 1_000_000,
                MetricsEndPoint = null,
            });

            var eps = new IPEndPoint[size];
            var observes = new byte[size][];
            var punches = new byte[size][];
            var forwards = new byte[size][];
            var opaque = new byte[256];
            for (var i = 0; i < size; i++)
            {
                var hw = 0x0248_4A00_0010_0000UL + (ulong)(i + 1);
                var dstHw = 0x0248_4A00_0010_0000UL + (ulong)(((i + 1) % size) + 1);
                eps[i] = new IPEndPoint(IPAddress.Loopback, 20_000 + (i % 40_000));
                observes[i] = UdpRelayProtocol.EncodeEndpointObserve(hw, (ulong)(i + 1));
                punches[i] = UdpRelayProtocol.EncodePunchRequest(hw, dstHw, (ulong)(i + 100));
                new NicFrameHeader(dstHw, hw, NicProtocolTags.Flip, (ushort)(opaque.Length - NicFrameHeader.ByteSize), NicFrameAttributes.None).WriteTo(opaque);
                forwards[i] = UdpRelayProtocol.EncodeRelayForward(1, hw, dstHw, opaque);
            }

            return new RelayBenchState
            {
                Server = server,
                PeerEndPoints = eps,
                ObservePackets = observes,
                PunchPackets = punches,
                ForwardPackets = forwards,
            };
        }

        public long Run(int size, object? state)
        {
            var s = (RelayBenchState)state!;
            long emittedBytes = 0;
            void Sink(byte[] bytes, IPEndPoint _, int __) => emittedBytes += bytes.Length;

            var now = Stopwatch.GetTimestamp();
            for (var i = 0; i < size; i++)
            {
                s.Server.ProcessDatagram(s.ObservePackets[i], s.PeerEndPoints[i], 0, Sink, now);
            }

            for (var i = 0; i < size; i++)
            {
                s.Server.ProcessDatagram(s.PunchPackets[i], s.PeerEndPoints[i], 0, Sink, now);
                s.Server.ProcessDatagram(s.ForwardPackets[i], s.PeerEndPoints[i], 0, Sink, now);
            }

            return emittedBytes;
        }
    }
}
