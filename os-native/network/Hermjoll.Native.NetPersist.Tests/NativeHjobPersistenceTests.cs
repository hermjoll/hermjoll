using System.Buffers.Binary;
using System.Security.Cryptography;
using Hermjoll.Native.Persistence;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;
using Verdandi.Frontend;
using Verdandi.Interpreter;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Verdandi.Stdlib;
using Xunit;

namespace Hermjoll.Native.NetPersist.Tests;

/// <summary>
/// Zero-mock on-chip tests for <c>persist/hjob_store</c>, <c>persist/s3fifo_cache</c>, and
/// <c>persist/checkpoint</c> running directly on <c>8x8</c> BSP <see cref="ChipSimulator"/>
/// against live file-backed <see cref="DiskEdgeActor"/> (<c>.hdsk</c>), <see cref="CryptoEdgeActor"/>,
/// and <see cref="ClockEdgeActor"/>.
/// </summary>
public sealed class NativeHjobPersistenceTests
{
    private static SecureRandom CreateDeterministicRng(long seed)
    {
        var gen = new DigestRandomGenerator(new Sha256Digest());
        gen.AddSeedMaterial(seed);
        return new SecureRandom(gen);
    }

    private static (CapabilityToken DiskCap, CapabilityToken CryptoCap, BufferCap SectorBuf, BufferCap HashInBuf, BufferCap DigestBuf, BufferCap IndexBuf, BufferCap SbABuf, BufferCap SbBBuf)
        AttachStorageAndCryptoHardware(PeripheralBus bus, DiskEdgeActor disk, CryptoEdgeActor crypto)
    {
        var diskDesc = bus.AttachPeripheral(disk);
        var cryptoDesc = bus.AttachPeripheral(crypto);

        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, diskDesc.DeviceId).PayloadBytes.Span, out var diskCap));
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryptoDesc.DeviceId).PayloadBytes.Span, out var cryptoCap));

        Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var sectorBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var indexBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var sbABuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var sbBBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 8192).PayloadBytes.Span, out var hashInBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 128).PayloadBytes.Span, out var digestBuf));

        return (diskCap, cryptoCap, sectorBuf, hashInBuf, digestBuf, indexBuf, sbABuf, sbBBuf);
    }

    [Fact]
    public void NativeHjobStore_FileBacked_Hdsk_Write_FlushBarrier_ColdReboot_And_Sha256Verify_On_8x8_Chip()
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob

            // Stages a RawLeaf (child) HJOB into sector_buf + hash_in_buf with "HERMJOLL-OBJ-V1\0" prefix.
            func StageLeaf
                sector_buf : mut io.BufferCap
                hash_in_buf : mut io.BufferCap
                seed : u64
            yields (u16, u32, u32)
                let hdr = hjob.MakeHjobHeader(
                    kind = hjob.KindRawLeaf(),
                    flags = 0u8,
                    child_count = 0u32,
                    payload_len = 128u32,
                    logical_size = 128u64,
                    schema_tag = 1u32)
                let (st, env_len, hash_len) = hjob.StageHjobEnvelopeForHashAndDisk(
                    sector_buf = borrow! sector_buf,
                    hash_in_buf = borrow! hash_in_buf,
                    hdr = hdr,
                    child0 = hjob.ZeroHash256(),
                    has_child0 = false,
                    payload_seed = seed)
                let _ = sector_buf.Release()
                let _ = hash_in_buf.Release()
                ret (st, env_len, hash_len)
            end

            // Stages a StructNode (parent) HJOB referencing the child hash in digest_buf[0..32].
            func StageParentWithChild
                sector_buf : mut io.BufferCap
                hash_in_buf : mut io.BufferCap
                child_digest_buf : mut io.BufferCap
                seed : u64
            yields (u16, u32, u32)
                let child_h = hjob.ReadHash256FromBuffer(buf = borrow! child_digest_buf, offset = 0u32)
                let hdr = hjob.MakeHjobHeader(
                    kind = hjob.KindStructNode(),
                    flags = 0u8,
                    child_count = 1u32,
                    payload_len = 64u32,
                    logical_size = 192u64,
                    schema_tag = 2u32)
                let (st, env_len, hash_len) = hjob.StageHjobEnvelopeForHashAndDisk(
                    sector_buf = borrow! sector_buf,
                    hash_in_buf = borrow! hash_in_buf,
                    hdr = hdr,
                    child0 = child_h,
                    has_child0 = true,
                    payload_seed = seed)
                let _ = sector_buf.Release()
                let _ = hash_in_buf.Release()
                let _ = child_digest_buf.Release()
                ret (st, env_len, hash_len)
            end

            // Commits both child & parent into HjobBlockStore, pins recursive Merkle DAG,
            // serializes index (sector 2) + superblock A (sector 0), and executes live hardware FlushBarrier!
            func CommitStoreAndHardwareBarrier
                child_digest_buf : mut io.BufferCap
                parent_digest_buf : mut io.BufferCap
                idx_buf : mut io.BufferCap
                sb_buf : mut io.BufferCap
                disk_cap : io.DeviceCap
                clock_cap : io.DeviceCap
            yields (u16, u32, u32, u64, u64, u64)
                let child_h = hjob.ReadHash256FromBuffer(buf = borrow! child_digest_buf, offset = 0u32)
                let parent_h = hjob.ReadHash256FromBuffer(buf = borrow! parent_digest_buf, offset = 0u32)
                let store = hjob.NewHjobBlockStore()
                let (s1, sec1, _) = store.PutBlock(
                    h = child_h,
                    kind = hjob.KindRawLeaf(),
                    payload_len = 128u32,
                    has_child0 = false,
                    child0_hash = hjob.ZeroHash256(),
                    has_child1 = false,
                    child1_hash = hjob.ZeroHash256())
                let (s2, sec2, _) = store.PutBlock(
                    h = parent_h,
                    kind = hjob.KindStructNode(),
                    payload_len = 64u32,
                    has_child0 = true,
                    child0_hash = child_h,
                    has_child1 = false,
                    child1_hash = hjob.ZeroHash256())
                let (pin_st, pin_cnt) = store.PinRecursiveDag(root_hash = parent_h)
                let (idx_st, _) = store.SerializeIndexToBuffer(idx_buf = borrow! idx_buf)
                let (disk_blocks, flush_gen, ticks) = hjob.ExecuteHardwareDiskFlushBarrier(disk_cap = disk_cap, clock_cap = clock_cap)
                let (sb_prep_st, sb_sec, sb_seq, _) = store.PrepareNextSuperblockCommit(
                    sb_buf = borrow! sb_buf,
                    signed_root_seq = 1u64,
                    signed_root_hash = parent_h,
                    delta_anchor_seq = 0u64,
                    flush_gen = flush_gen)
                let _ = child_digest_buf.Release()
                let _ = parent_digest_buf.Release()
                let _ = idx_buf.Release()
                let _ = sb_buf.Release()
                let ok_st = (((s1.BitOr(other = s2)).BitOr(other = pin_st)).BitOr(other = idx_st)).BitOr(other = sb_prep_st)
                ret (ok_st, sec1, sec2, pin_cnt.ToU64(), sb_sec.AddWrap(other = sb_seq.Shl(bits = 8u32)), disk_blocks.AddWrap(other = flush_gen.Shl(bits = 16u32)).AddWrap(other = ticks.Shl(bits = 32u32)))
            end

            // Cold-reboot recovery: selects active A/B superblock, deserializes HIDX index, restores superblock monotonicity,
            // looks up parent & child sectors, checks Merkle pin state, and prepares sector for CryptoEdgeActor SHA-256 verification!
            func RecoverAndPrepareVerify
                sb_a_buf : mut io.BufferCap
                sb_b_buf : mut io.BufferCap
                idx_buf : mut io.BufferCap
                sector_buf : mut io.BufferCap
                hash_in_buf : mut io.BufferCap
                expected_hash_buf : mut io.BufferCap
            yields (u16, u32, u32, bool, u64)
                let (sb_st, slot, sb) = hjob.SelectActiveSuperblock(sb_a_buf = borrow! sb_a_buf, sb_b_buf = borrow! sb_b_buf)
                let store = hjob.NewHjobBlockStore()
                let idx_st = store.DeserializeIndexFromBuffer(idx_buf = borrow! idx_buf)
                let rst_st = store.RestoreSuperblockState(chosen_slot = slot, sb = sb)
                let target_h = hjob.ReadHash256FromBuffer(buf = borrow! expected_hash_buf, offset = 0u32)
                let (lk_st, sec, plen, _) = store.LookupSector(h = target_h)
                let pinned = store.IsPinned(h = target_h)
                let (prep_st, _, hash_len) = hjob.PrepareDiskSectorForSha256Verify(
                    sector_buf = borrow! sector_buf,
                    hash_in_buf = borrow! hash_in_buf)
                let _ = sb_a_buf.Release()
                let _ = sb_b_buf.Release()
                let _ = idx_buf.Release()
                let _ = sector_buf.Release()
                let _ = hash_in_buf.Release()
                let _ = expected_hash_buf.Release()
                let st = (((sb_st.BitOr(other = idx_st)).BitOr(other = rst_st)).BitOr(other = lk_st)).BitOr(other = prep_st)
                ret (st, sec, hash_len, pinned and (plen > 0u32), sb.commit_seq.AddWrap(other = slot.ToU64().Shl(bits = 32u32)))
            end

            func VerifyRecoveredHash
                digest_buf : mut io.BufferCap
                expected_hash_buf : mut io.BufferCap
            yields u16
                let expected = hjob.ReadHash256FromBuffer(buf = borrow! expected_hash_buf, offset = 0u32)
                let st = hjob.VerifyHjobDigestInBuffer(digest_buf = borrow! digest_buf, digest_offset = 0u32, expected_hash = expected)
                let _ = digest_buf.Release()
                let _ = expected_hash_buf.Release()
                ret st
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(
            driver,
            driverNamespace: "hjob_cold_test",
            extraRootTemplates:
            [
                "Main",
                "StageLeaf",
                "StageParentWithChild",
                "CommitStoreAndHardwareBarrier",
                "RecoverAndPrepareVerify",
                "VerifyRecoveredHash",
                "DeviceCap__Release",
                "BufferCap__Release",
            ]);
        var container = linked.Container!;
        var devCapTag = NativeChipHarness.FindStructTagId(container, "DeviceCap__Release");
        var bufCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");

        var hdskPath = Path.Combine(Path.GetTempPath(), $"hermjoll_r705_cold_{Guid.NewGuid():N}.hdsk");
        byte[] expectedChildHash;
        byte[] expectedParentHash;
        uint childSector;
        uint parentSector;

        try
        {
            // === BOOT 1: Native Verdandi writes child + parent HJOB Merkle DAG to .hdsk + FlushBarrier ===
            {
                var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
                var sim = new ChipSimulator(container, cfg);
                var bus = new PeripheralBus(sim);
                using var disk = DiskEdgeActor.OpenFile(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, hdskPath, blockCount: 64);
                var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: CreateDeterministicRng(101));
                var (diskCap, cryptoCap, sectorBuf, hashInBuf, digestBuf, idxBuf, sbABuf, _) = AttachStorageAndCryptoHardware(bus, disk, crypto);
                Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 128).PayloadBytes.Span, out var parentDigestBuf));

                // 1. Stage leaf in native Verdandi on 8x8 BSP chip.
                var tile0 = sim.GetTile(0);
                var leafOut = NativeChipHarness.RunTemplateOnTile0(
                    sim,
                    NativeChipHarness.FindTemplate(container, "StageLeaf"),
                    [
                        NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, sectorBuf),
                        NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, hashInBuf),
                        tile0.AllocateNum64U64Node(0x1122_3344_5566_7788UL),
                    ]);
                Assert.Equal((ushort)0, leafOut.Left!.AsU16());
                var leafHashLen = leafOut.Right!.Right!.AsU32();
                Assert.Equal(16u + 32u + 128u, leafHashLen);

                // Compute real SHA-256 via live CryptoEdgeActor DMA!
                var shaLeaf = bus.Send(cryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.DmaBuffers, new CryptoDmaEnvelope(hashInBuf, 0, leafHashLen, digestBuf, 0, 64).Encode());
                Assert.True(shaLeaf.Succeeded);
                expectedChildHash = new byte[32];
                Assert.True(bus.Buffers.TryReadComputeBytes(digestBuf, 0, expectedChildHash, out _));

                // Cross-check SHA-256 against raw .NET SHA256 on exact DMA input slice!
                var leafHashInput = new byte[leafHashLen];
                Assert.True(bus.Buffers.TryReadComputeBytes(hashInBuf, 0, leafHashInput, out _));
                Assert.Equal(SHA256.HashData(leafHashInput), expectedChildHash);

                // Write leaf sector (sector 4) via DiskEdgeActor!
                childSector = 4;
                Assert.True(bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(sectorBuf, childSector, 1).Encode()).Succeeded);

                // 2. Stage parent StructNode referencing child's SHA-256 in native Verdandi.
                tile0.ResetTileGraph();
                var parentOut = NativeChipHarness.RunTemplateOnTile0(
                    sim,
                    NativeChipHarness.FindTemplate(container, "StageParentWithChild"),
                    [
                        NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, sectorBuf),
                        NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, hashInBuf),
                        NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, digestBuf),
                        tile0.AllocateNum64U64Node(0xAABB_CCDD_EEFF_0011UL),
                    ]);
                Assert.Equal((ushort)0, parentOut.Left!.AsU16());
                var parentHashLen = parentOut.Right!.Right!.AsU32();
                Assert.Equal(16u + 32u + 32u + 64u, parentHashLen);

                var shaParent = bus.Send(cryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.DmaBuffers, new CryptoDmaEnvelope(hashInBuf, 0, parentHashLen, parentDigestBuf, 0, 64).Encode());
                Assert.True(shaParent.Succeeded);
                expectedParentHash = new byte[32];
                Assert.True(bus.Buffers.TryReadComputeBytes(parentDigestBuf, 0, expectedParentHash, out _));

                parentSector = 5;
                Assert.True(bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(sectorBuf, parentSector, 1).Encode()).Succeeded);

                // 3. Commit HjobBlockStore index + superblock A + live hardware DiskEdgeActor FlushBarrier from native Verdandi!
                tile0.ResetTileGraph();
                var commitOut = NativeChipHarness.RunTemplateOnTile0(
                    sim,
                    NativeChipHarness.FindTemplate(container, "CommitStoreAndHardwareBarrier"),
                    [
                        NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, digestBuf),
                        NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, parentDigestBuf),
                        NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, idxBuf),
                        NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, sbABuf),
                        NativeChipHarness.BuildDeviceCapArg(sim, devCapTag, disk.ActorId, (ushort)DeviceKind.LocalStorage, CapPermissions.All),
                        NativeChipHarness.BuildDeviceCapArg(sim, devCapTag, DeviceDirectoryEdgeActor.ClockActorId, (ushort)DeviceKind.Clock, CapPermissions.Send | CapPermissions.Read),
                    ]);

                Assert.Equal((ushort)0, commitOut.Left!.AsU16());
                Assert.Equal(childSector, commitOut.Right!.Left!.AsU32());
                Assert.Equal(parentSector, commitOut.Right!.Right!.Left!.AsU32());
                Assert.Equal(2UL, commitOut.Right!.Right!.Right!.Left!.AsU64()); // Both parent & child recursively pinned!
                var sbPacked = commitOut.Right!.Right!.Right!.Right!.Left!.AsU64();
                Assert.Equal(0UL, sbPacked & 0xFFUL); // Superblock A = sector 0
                Assert.Equal(1UL, sbPacked >> 8);     // commit_seq == 1
                Assert.True(disk.FlushGeneration >= 1UL);

                // Flush index sector 2 & superblock A sector 0 to .hdsk, then final hardware fsync barrier!
                Assert.True(bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(idxBuf, 2, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(sbABuf, 0, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.FlushBarrier).Succeeded);
            }

            // === BOOT 2 (COLD REBOOT): Brand-new 8x8 ChipSimulator (zero SRAM) + brand-new DiskEdgeActor on same .hdsk! ===
            {
                var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
                var coldSim = new ChipSimulator(container, cfg);
                Assert.Equal(0UL, coldSim.GlobalStep);
                var coldBus = new PeripheralBus(coldSim);
                using var coldDisk = DiskEdgeActor.OpenFile(coldBus.Directory.AllocatePeripheralActorId(), coldBus.Buffers, hdskPath, blockCount: 64);
                var coldCrypto = new CryptoEdgeActor(coldBus.Directory.AllocatePeripheralActorId(), coldBus.Buffers, secureRandom: CreateDeterministicRng(202));
                var (diskCap, cryptoCap, sectorBuf, hashInBuf, digestBuf, idxBuf, sbABuf, sbBBuf) = AttachStorageAndCryptoHardware(coldBus, coldDisk, coldCrypto);
                Assert.True(BufferCap.TryReadFrom(coldBus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 128).PayloadBytes.Span, out var expectedHashBuf));

                // DMA-read superblocks A & B + index + parent data sector directly from .hdsk!
                Assert.True(coldBus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(sbABuf, 0, 1).Encode()).Succeeded);
                Assert.True(coldBus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(sbBBuf, 1, 1).Encode()).Succeeded);
                Assert.True(coldBus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(idxBuf, 2, 1).Encode()).Succeeded);
                Assert.True(coldBus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(sectorBuf, parentSector, 1).Encode()).Succeeded);
                Assert.True(coldBus.Buffers.TryWriteComputeBytes(expectedHashBuf, 0, expectedParentHash, out _));

                var recOut = NativeChipHarness.RunTemplateOnTile0(
                    coldSim,
                    NativeChipHarness.FindTemplate(container, "RecoverAndPrepareVerify"),
                    [
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, sbABuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, sbBBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, idxBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, sectorBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, hashInBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, expectedHashBuf),
                    ]);
                Assert.Equal((ushort)0, recOut.Left!.AsU16());
                Assert.Equal(parentSector, recOut.Right!.Left!.AsU32());
                var recoveredHashLen = recOut.Right!.Right!.Left!.AsU32();
                Assert.True(recOut.Right!.Right!.Right!.Left!.AsBool()); // Still pinned after cold reboot!
                Assert.Equal(1UL, recOut.Right!.Right!.Right!.Right!.AsU64()); // commit_seq == 1 on slot A (0)

                // Hardware CryptoEdgeActor hashes recovered block -> native Verdandi verifies SHA-256!
                Assert.True(coldBus.Send(cryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.DmaBuffers, new CryptoDmaEnvelope(hashInBuf, 0, recoveredHashLen, digestBuf, 0, 64).Encode()).Succeeded);
                coldSim.GetTile(0).ResetTileGraph();
                var verifyOut = NativeChipHarness.RunTemplateOnTile0(
                    coldSim,
                    NativeChipHarness.FindTemplate(container, "VerifyRecoveredHash"),
                    [
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, digestBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, expectedHashBuf),
                    ]);
                Assert.Equal((ushort)0, verifyOut.AsU16());

                // Also verify child leaf block recovered intact from .hdsk!
                Assert.True(coldBus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(sectorBuf, childSector, 1).Encode()).Succeeded);
                Assert.True(coldBus.Buffers.TryWriteComputeBytes(expectedHashBuf, 0, expectedChildHash, out _));
                coldSim.GetTile(0).ResetTileGraph();
                var childRec = NativeChipHarness.RunTemplateOnTile0(
                    coldSim,
                    NativeChipHarness.FindTemplate(container, "RecoverAndPrepareVerify"),
                    [
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, sbABuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, sbBBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, idxBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, sectorBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, hashInBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, expectedHashBuf),
                    ]);
                Assert.Equal((ushort)0, childRec.Left!.AsU16());
                Assert.Equal(childSector, childRec.Right!.Left!.AsU32());
                var childRecLen = childRec.Right!.Right!.Left!.AsU32();
                Assert.True(childRec.Right!.Right!.Right!.Left!.AsBool()); // Transitively pinned child!

                Assert.True(coldBus.Send(cryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.DmaBuffers, new CryptoDmaEnvelope(hashInBuf, 0, childRecLen, digestBuf, 0, 64).Encode()).Succeeded);
                coldSim.GetTile(0).ResetTileGraph();
                var childVerify = NativeChipHarness.RunTemplateOnTile0(
                    coldSim,
                    NativeChipHarness.FindTemplate(container, "VerifyRecoveredHash"),
                    [
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, digestBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, expectedHashBuf),
                    ]);
                Assert.Equal((ushort)0, childVerify.AsU16());

                // Negative control: 1-bit flip inside persisted block payload -> native Verdandi detects ErrHashMismatch (0x82C0)!
                var tamperedByte = new byte[1];
                Assert.True(coldBus.Buffers.TryReadComputeBytes(hashInBuf, 48, tamperedByte, out _));
                tamperedByte[0] ^= 0x01;
                Assert.True(coldBus.Buffers.TryWriteComputeBytes(hashInBuf, 48, tamperedByte, out _));
                Assert.True(coldBus.Send(cryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.DmaBuffers, new CryptoDmaEnvelope(hashInBuf, 0, childRecLen, digestBuf, 0, 64).Encode()).Succeeded);
                coldSim.GetTile(0).ResetTileGraph();
                var bitFlipOut = NativeChipHarness.RunTemplateOnTile0(
                    coldSim,
                    NativeChipHarness.FindTemplate(container, "VerifyRecoveredHash"),
                    [
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, digestBuf),
                        NativeChipHarness.BuildBufferCapArg(coldSim, bufCapTag, expectedHashBuf),
                    ]);
                Assert.Equal((ushort)0x82C0, bitFlipOut.AsU16());
            }
        }
        finally
        {
            if (File.Exists(hdskPath))
            {
                File.Delete(hdskPath);
            }
        }
    }

    [Fact]
    public void NativeHjobStore_NegativeControls_Flags_Magic_TornSuperblock_DanglingChild_And_PinnedDelete()
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob

            func RunNegativeControls
                buf_a : mut io.BufferCap
                buf_b : mut io.BufferCap
            yields (u16, u16, u16, u16, u16, u8, u64)
                // 1. Unknown flags != 0 MUST fail closed with ErrInvalidFlags (0x82C6).
                let bad_flags = hjob.MakeHjobHeader(kind = 1u8, flags = 1u8, child_count = 0u32, payload_len = 16u32, logical_size = 16u64, schema_tag = 0u32)
                let st_flags = hjob.EncodeHjobHeaderToBuffer(buf = borrow! buf_a, offset = 0u32, hdr = bad_flags)

                // 2. Corrupt magic MUST fail closed with ErrInvalidMagic (0x82C1).
                let w_bad = buf_a.StoreU32(offset = 0u32, value = 0xDEAD_BEEFu32)
                var st_magic : u16 = 0u16
                if w_bad == 0u64 then
                    let (dec_m, _) = hjob.DecodeHjobHeaderFromBuffer(buf = borrow! buf_a, offset = 0u32)
                    st_magic = dec_m
                end

                // 3. Torn Superblock B (higher commit_seq=2 with corrupted byte) MUST fall back to valid Superblock A (commit_seq=1)!
                let sb_a = hjob.DiskSuperblock with
                    magic = hjob.HdskMagic()
                    version = 1u32
                    commit_seq = 1u64
                    active_blocks = 2u32
                    index_count = 2u32
                    bitmap_lo = 3u64
                    bitmap_hi = 0u64
                    signed_root_seq = 1u64
                    signed_root_hash = hjob.MakeHash256(w0 = 11u64, w1 = 22u64, w2 = 33u64, w3 = 44u64)
                    delta_anchor_seq = 0u64
                    flush_gen = 1u64
                    crc32 = 0u32
                end
                let sb_b = hjob.DiskSuperblock with
                    magic = hjob.HdskMagic()
                    version = 1u32
                    commit_seq = 2u64
                    active_blocks = 3u32
                    index_count = 3u32
                    bitmap_lo = 7u64
                    bitmap_hi = 0u64
                    signed_root_seq = 2u64
                    signed_root_hash = hjob.MakeHash256(w0 = 99u64, w1 = 88u64, w2 = 77u64, w3 = 66u64)
                    delta_anchor_seq = 5u64
                    flush_gen = 2u64
                    crc32 = 0u32
                end
                let (enc_a_st, _) = hjob.EncodeSuperblockToBuffer(buf = borrow! buf_a, sb = sb_a)
                let (enc_b_st, _) = hjob.EncodeSuperblockToBuffer(buf = borrow! buf_b, sb = sb_b)
                var sb_sel_st : u16 = 0x82C2u16
                var chosen_slot : u8 = 9u8
                var chosen_seq : u64 = 0u64
                if (enc_a_st == 0u16) and (enc_b_st == 0u16) then
                    // Simulate torn write on slot B by flipping 1 byte inside payload!
                    let orig = buf_b.LoadU8(offset = 16u32)
                    let w_corrupt = buf_b.StoreU8(offset = 16u32, value = orig.BitXor(other = 0x80u8))
                    if w_corrupt == 0u64 then
                        let (sel_st, slot_id, sb_chosen) = hjob.SelectActiveSuperblock(sb_a_buf = borrow! buf_a, sb_b_buf = borrow! buf_b)
                        sb_sel_st = sel_st
                        chosen_slot = slot_id
                        chosen_seq = sb_chosen.commit_seq
                    end
                end

                // 4. Dangling child hash rejected fail-closed with ErrDanglingChild (0x82C8) & deleting pinned block rejected (0x82C3)!
                let store = hjob.NewHjobBlockStore()
                let missing_child = hjob.MakeHash256(w0 = 0xABCDu64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                let parent_h = hjob.MakeHash256(w0 = 0x1234u64, w1 = 4u64, w2 = 5u64, w3 = 6u64)
                let (st_dangle, _, _) = store.PutBlock(
                    h = parent_h,
                    kind = 3u8,
                    payload_len = 32u32,
                    has_child0 = true,
                    child0_hash = missing_child,
                    has_child1 = false,
                    child1_hash = hjob.ZeroHash256())
                let (_, _, _) = store.PutBlock(
                    h = missing_child,
                    kind = 1u8,
                    payload_len = 32u32,
                    has_child0 = false,
                    child0_hash = hjob.ZeroHash256(),
                    has_child1 = false,
                    child1_hash = hjob.ZeroHash256())
                let (_, _) = store.PinRecursiveDag(root_hash = missing_child)
                let st_del_pinned = store.DeleteUnpinned(h = missing_child)

                let _ = buf_a.Release()
                let _ = buf_b.Release()
                ret (st_flags, st_magic, st_dangle, st_del_pinned, sb_sel_st, chosen_slot, chosen_seq)
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(
            driver,
            driverNamespace: "hjob_neg_test",
            extraRootTemplates: ["Main", "RunNegativeControls", "BufferCap__Release"]);
        var container = linked.Container!;
        var bufCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var bufA, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var bufB, out _));

        var outVal = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "RunNegativeControls"),
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, bufA),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, bufB),
            ]);

        Assert.True(outVal.Left!.AsU16() == (ushort)0x82C6, $"NegControls outVal={outVal}");
        Assert.Equal((ushort)0x82C1, outVal.Right!.Left!.AsU16());
        Assert.Equal((ushort)0x82C8, outVal.Right!.Right!.Left!.AsU16());
        Assert.Equal((ushort)0x82C3, outVal.Right!.Right!.Right!.Left!.AsU16());
        Assert.Equal((ushort)0, outVal.Right!.Right!.Right!.Right!.Left!.AsU16());
        Assert.Equal((byte)0, outVal.Right!.Right!.Right!.Right!.Right!.Left!.AsU8()); // Fallback to slot A (0)!
        Assert.Equal(1UL, outVal.Right!.Right!.Right!.Right!.Right!.Right!.AsU64()); // commit_seq == 1!
    }

    [Fact]
    public void NativeS3FifoCache_ScanResistance_GhostPromotion_PinImmutability_FreqClamping_And_T0T3Residency_On_Chip()
    {
        const string driver = """
            import persist/s3fifo_cache as s3

            func Main yields (bool, u8, u8, u16, u16, u64)
                // Budget: 6144 bytes total, 2048 bytes Small (2x 1024B), 4096 bytes Main (4x 1024B).
                let c = s3.NewS3FifoCache(max_total_bytes = 6144u32, max_small_bytes = 2048u32, ghost_cap = 8)

                // 1. Insert pinned CodeBundle (key=100, enters Main directly, pinned=true, dirty=true at T1).
                let (st_pin, q_pin, _) = c.Insert(key = 100u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = true, is_dirty = true)
                // Insert hot RegionImage (key=200, enters Main directly, unpinned, hit 5 times -> freq MUST clamp to 3!).
                let (st_hot, _, _) = c.Insert(key = 200u64, byte_len = 1024u32, kind = 5u8, tier = s3.TierT1Ram(), is_pinned = false, is_dirty = false)
                let (_, _, _) = c.Access(key = 200u64)
                let (_, _, _) = c.Access(key = 200u64)
                let (_, _, _) = c.Access(key = 200u64)
                let (_, _, _) = c.Access(key = 200u64)
                let (_, freq_clamped, _) = c.Access(key = 200u64)

                // 2. Flood 10 one-shot RawLeaf blocks (keys 1..10) exceeding total budget > 2x!
                var k : u64 = 1u64
                while k <= 10u64 do
                    let (_, _, _) = c.Insert(key = k, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = false, is_dirty = false)
                    k = k.AddWrap(other = 1u64)
                end

                // PinSet immutability + scan-resistance: BOTH pinned key 100 AND hot key 200 MUST survive!
                let pin_survived = c.Contains(key = 100u64)
                let hot_survived = c.Contains(key = 200u64)
                let budget_ok = c.TotalBytes() <= 6144u32
                let ghost_before = c.GhostLen()

                // 3. Re-insert evicted cold RawLeaf key=1 -> MUST hit Ghost, decrement ghost_len, and promote directly to Main (queue=2)!
                let (st_gh, q_ghost_promoted, was_ghost) = c.Insert(key = 1u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = false, is_dirty = false)
                let ghost_after = c.GhostLen()
                let ghost_accounting_ok = was_ghost and ((q_ghost_promoted == s3.QueueMain()) and (ghost_after == (ghost_before - 1)))

                // 4. Tier T0-T3 residency transitions & dirty-pinned flush guard!
                // Demoting dirty pinned key=100 from T1 -> T2 WITHOUT flush MUST fail with ErrCachePinnedDirty (0x82C6)!
                let st_dirty_reject = c.TransitionTier(key = 100u64, target_tier = s3.TierT2Disk(), is_flushed = false)
                // Flushing to T2 succeeds, then promoting to T0 Chip SRAM succeeds!
                let st_flush_ok = c.TransitionTier(key = 100u64, target_tier = s3.TierT2Disk(), is_flushed = true)
                let st_promo_t0 = c.TransitionTier(key = 100u64, target_tier = s3.TierT0Sram(), is_flushed = true)
                let t0_ok = (c.GetTier(key = 100u64) == s3.TierT0Sram()) and (c.t0_bytes == 1024u32)

                let ok1 = ((st_pin == 0u16) and (st_hot == 0u16)) and ((st_gh == 0u16) and (q_pin == s3.QueueMain()))
                let ok2 = (pin_survived and hot_survived) and (budget_ok and ghost_accounting_ok)
                let ok3 = ((st_flush_ok == 0u16) and (st_promo_t0 == 0u16)) and t0_ok
                let all_ok = (ok1 and ok2) and ok3
                ret (all_ok, freq_clamped, q_ghost_promoted, st_dirty_reject, st_promo_t0, c.Evictions())
            end
            """;

        var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(driver, driverNamespace: "s3fifo_test");
        var container = linked.Container!;

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        sim.LoadEntry();
        var res = sim.RunParallel(maxSteps: 5_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm);

        var entryTpl = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var outVal = entryTpl.RootPortCount >= 2 ? sim.ReadRootValue(1) : res.NormalForm;

        // Differential parity check on Verdandi.Interpreter!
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
            ["s3fifo_test"] = driver,
        };
        var fe = FrontendPipeline.CompileMultiNamespace(nsSources, "s3fifo_test", new FrontendOptions("s3fifo_test", ComputeHashes: false), new HashSet<string> { VerdandiStdlibCatalog.IoNamespace });
        Assert.False(fe.HasErrors, string.Join("; ", fe.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var eval = VerdandiEvaluator.Evaluate(IrLowerer.Lower(fe), "Main", options: new InterpreterOptions(MaxSteps: 5_000_000));
        Assert.True(eval.Succeeded, eval.RuntimeError);
        var tuple = Assert.IsType<TupleValue>(eval.Value);
        Assert.True(((BoolValue)tuple.Elements[0]).Value, $"Interp={tuple.ToCanonicalString()} Chip={outVal}");
        Assert.Equal(3UL, ((UIntValue)tuple.Elements[1]).Value);
        Assert.Equal(2UL, ((UIntValue)tuple.Elements[2]).Value);
        Assert.Equal(0x82C6UL, ((UIntValue)tuple.Elements[3]).Value);

        Assert.True(outVal.Left!.AsBool(), $"S3Fifo Interp={tuple.ToCanonicalString()} Chip={outVal}");
        Assert.Equal((byte)3, outVal.Right!.Left!.AsU8());               // freq clamped strictly to 3!
        Assert.Equal((byte)2, outVal.Right!.Right!.Left!.AsU8());        // ghost-hit promoted to Main (2)!
        Assert.Equal((ushort)0x82C6, outVal.Right!.Right!.Right!.Left!.AsU16()); // dirty-pinned demotion rejected!
        Assert.Equal((ushort)0, outVal.Right!.Right!.Right!.Right!.Left!.AsU16());
        Assert.True(outVal.Right!.Right!.Right!.Right!.Right!.AsU64() >= 4UL);
    }

    [Fact]
    public void NativeCheckpoint_Hchk_Hgal_DeltaJournal_PowerLossRecovery_Undo_And_ForkConflictMerge_On_Chip()
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob
            import persist/checkpoint as chk

            func RunCheckpointAndRecoverySuite
                chk_buf : mut io.BufferCap
                gal_buf : mut io.BufferCap
                jrn_buf : mut io.BufferCap
            yields (bool, u32, u64, u64, u32, u16, u64)
                // 1. "HCHK" round-trip + fail-closed unknown flags check (0x0004 -> 0x82C6).
                let snap = chk.CheckpointSnapshot with
                    magic = chk.HchkMagic()
                    version = 1u16
                    flags = chk.HchkFlagCausalBarrier()
                    compartment_id = 7u64
                    checkpoint_seq = 3u64
                    clock_ticks = 99000u64
                    prev_checkpoint_hash = hjob.MakeHash256(w0 = 1u64, w1 = 2u64, w2 = 3u64, w3 = 4u64)
                    code_bundle_hash = hjob.MakeHash256(w0 = 5u64, w1 = 6u64, w2 = 7u64, w3 = 8u64)
                    region_table_root = hjob.MakeHash256(w0 = 9u64, w1 = 10u64, w2 = 11u64, w3 = 12u64)
                    cap_table_root = hjob.MakeHash256(w0 = 13u64, w1 = 14u64, w2 = 15u64, w3 = 16u64)
                    delta_log_anchor_seq = 1u64
                    region_count = 8u32
                    dirty_region_count = 2u32
                end
                let st_hchk_enc = chk.EncodeHchkToBuffer(buf = borrow! chk_buf, offset = 0u32, chk = snap)
                var hchk_ok : bool = false
                if st_hchk_enc == 0u16 then
                    let (st_hchk_dec, dec_snap) = chk.DecodeHchkFromBuffer(buf = borrow! chk_buf, offset = 0u32)
                    let bad_snap = chk.CheckpointSnapshot with
                        magic = chk.HchkMagic()
                        version = 1u16
                        flags = 0x0004u16
                        compartment_id = 7u64
                        checkpoint_seq = 3u64
                        clock_ticks = 99000u64
                        prev_checkpoint_hash = hjob.ZeroHash256()
                        code_bundle_hash = hjob.ZeroHash256()
                        region_table_root = hjob.ZeroHash256()
                        cap_table_root = hjob.ZeroHash256()
                        delta_log_anchor_seq = 0u64
                        region_count = 1u32
                        dirty_region_count = 1u32
                    end
                    let st_hchk_bad = chk.EncodeHchkToBuffer(buf = borrow! chk_buf, offset = 256u32, chk = bad_snap)
                    hchk_ok = (st_hchk_dec == 0u16) and ((dec_snap.checkpoint_seq == 3u64) and (st_hchk_bad == 0x82C6u16))
                end

                // 2. "HGAL" Gallery layout snapshot round-trip.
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
                let st_gal_enc = chk.EncodeHgalToBuffer(buf = borrow! gal_buf, offset = 0u32, gal = gal)
                var hgal_ok : bool = false
                if st_gal_enc == 0u16 then
                    let (st_gal_dec, dec_gal) = chk.DecodeHgalFromBuffer(buf = borrow! gal_buf, offset = 0u32)
                    let g1 = (st_gal_dec == 0u16) and ((dec_gal.slot_count == 2u32) and (dec_gal.yaw_milli == -150))
                    let g2 = (dec_gal.slot_comp_ids[1] == 202u64) and (dec_gal.slot_pinned[0] == 1u8)
                    hgal_ok = g1 and g2
                end

                // 3. "HDLT" DeltaJournal write + simulated power-loss torn 5th record + recovery replay above anchor_seq=1!
                let jd0 = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 0u32, compartment_id = 7u64, log_seq = 1u64, event_val = 10u32)
                let jd1 = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 1u32, compartment_id = 7u64, log_seq = 2u64, event_val = 20u32)
                let jd2 = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 2u32, compartment_id = 7u64, log_seq = 3u64, event_val = 30u32)
                let jd3 = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 3u32, compartment_id = 7u64, log_seq = 4u64, event_val = 40u32)
                let jd4 = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 4u32, compartment_id = 7u64, log_seq = 5u64, event_val = 50u32)
                let jd_all = (((jd0.BitOr(other = jd1)).BitOr(other = jd2)).BitOr(other = jd3)).BitOr(other = jd4)
                var replayed : u32 = 0u32
                var highest_seq : u64 = 0u64
                var delta_acc : u64 = 0u64
                var torn_cnt : u32 = 0u32
                if jd_all == 0u16 then
                    // Inject power cut mid-record on slot 4 (corrupt payload byte -> CRC32 mismatch!).
                    let b4 = jrn_buf.LoadU8(offset = (4u32 * 32u32) + 24u32)
                    let w_torn = jrn_buf.StoreU8(offset = (4u32 * 32u32) + 24u32, value = b4.BitXor(other = 0x55u8))
                    if w_torn == 0u64 then
                        let (rp, hs, da, tc) = chk.ReplayDeltaJournalFromBuffer(buf = borrow! jrn_buf, max_slots = 16u32, anchor_seq = 1u64)
                        replayed = rp
                        highest_seq = hs
                        delta_acc = da
                        torn_cnt = tc
                    end
                end

                // 4. Non-destructive Undo timeline (1 -> 2 -> 3 -> Undo to 1 = rev 4 -> Undo to 3 = rev 5!).
                let tl_undo = chk.NewSignedRootTimeline()
                let (_, _) = tl_undo.CommitLocalRevision(new_root_hash = hjob.MakeHash256(w0 = 0xA1u64, w1 = 1u64, w2 = 0u64, w3 = 0u64), state_hash_w0 = 0x1111u64, delta_anchor_seq = 1u64)
                let (_, _) = tl_undo.CommitLocalRevision(new_root_hash = hjob.MakeHash256(w0 = 0xA2u64, w1 = 2u64, w2 = 0u64, w3 = 0u64), state_hash_w0 = 0x2222u64, delta_anchor_seq = 2u64)
                let (_, _) = tl_undo.CommitLocalRevision(new_root_hash = hjob.MakeHash256(w0 = 0xA3u64, w1 = 3u64, w2 = 0u64, w3 = 0u64), state_hash_w0 = 0x3333u64, delta_anchor_seq = 3u64)
                let (u1_st, u1_seq, u1_state) = tl_undo.UndoToRevision(target_seq = 1u64, new_root_hash = hjob.MakeHash256(w0 = 0xA4u64, w1 = 4u64, w2 = 0u64, w3 = 0u64))
                let (u2_st, u2_seq, u2_state) = tl_undo.UndoToRevision(target_seq = 3u64, new_root_hash = hjob.MakeHash256(w0 = 0xA5u64, w1 = 5u64, w2 = 0u64, w3 = 0u64))
                let u_a = ((u1_st == 0u16) and (u1_seq == 4u64)) and (u1_state == 0x1111u64)
                let u_b = ((u2_st == 0u16) and (u2_seq == 5u64)) and (u2_state == 0x3333u64)
                let undo_ok = u_a and u_b

                // 5. Offline ForkConflict detection & commutative deterministic merge across Node A and Node B!
                let node_a = chk.NewSignedRootTimeline()
                let node_b = chk.NewSignedRootTimeline()
                let base_h = hjob.MakeHash256(w0 = 0xB001u64, w1 = 1u64, w2 = 0u64, w3 = 0u64)
                let (_, _) = node_a.CommitLocalRevision(new_root_hash = base_h, state_hash_w0 = 0x100u64, delta_anchor_seq = 1u64)
                let (_, _) = node_b.CommitLocalRevision(new_root_hash = base_h, state_hash_w0 = 0x100u64, delta_anchor_seq = 1u64)
                // Divergent offline commits at seq=2 from same parent base_h:
                let head_a = hjob.MakeHash256(w0 = 0xAA02u64, w1 = 2u64, w2 = 0u64, w3 = 0u64)
                let head_b = hjob.MakeHash256(w0 = 0xBB02u64, w1 = 2u64, w2 = 0u64, w3 = 0u64)
                let (_, _) = node_a.CommitLocalRevision(new_root_hash = head_a, state_hash_w0 = 0xAA01u64, delta_anchor_seq = 2u64)
                let (_, _) = node_b.CommitLocalRevision(new_root_hash = head_b, state_hash_w0 = 0xBB02u64, delta_anchor_seq = 2u64)
                // Reconnect: unsigned remote root rejected (0x82C1); signed divergent root triggers ForkConflict (0x82C4)!
                let st_unsigned = node_a.IngestRemoteSignedRoot(remote_seq = 2u64, remote_root_hash = head_b, remote_parent_hash = base_h, remote_state_w0 = 0xBB02u64, sig_verified = false)
                let st_fork_a = node_a.IngestRemoteSignedRoot(remote_seq = 2u64, remote_root_hash = head_b, remote_parent_hash = base_h, remote_state_w0 = 0xBB02u64, sig_verified = true)
                let st_fork_b = node_b.IngestRemoteSignedRoot(remote_seq = 2u64, remote_root_hash = head_a, remote_parent_hash = base_h, remote_state_w0 = 0xAA01u64, sig_verified = true)
                let merge_h = hjob.MakeHash256(w0 = 0xCC03u64, w1 = 3u64, w2 = 0u64, w3 = 0u64)
                let (ma_st, ma_seq, ma_state) = node_a.ResolveForkMerge(merged_root_hash = merge_h)
                let (mb_st, mb_seq, mb_state) = node_b.ResolveForkMerge(merged_root_hash = merge_h)
                let (pa_a, pb_a) = node_a.LastMergeParents()
                let (pa_b, pb_b) = node_b.LastMergeParents()
                let canon_parents_ok = ((pa_a == pa_b) and (pb_a == pb_b)) and (pa_a < pb_a)
                let f1 = ((st_unsigned == 0x82C1u16) and (st_fork_a == 0x82C4u16)) and (st_fork_b == 0x82C4u16)
                let f2 = ((ma_st == 0u16) and (mb_st == 0u16)) and ((ma_seq == 3u64) and (mb_seq == 3u64))
                let f3 = ((ma_state == mb_state) and canon_parents_ok) and ((not node_a.IsConflicted()) and (not node_b.IsConflicted()))
                let fork_ok = (f1 and f2) and f3

                let _ = chk_buf.Release()
                let _ = gal_buf.Release()
                let _ = jrn_buf.Release()
                ret (((hchk_ok and hgal_ok) and (undo_ok and fork_ok)), replayed, highest_seq, delta_acc, torn_cnt, st_fork_a, ma_state)
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(
            driver,
            driverNamespace: "chk_suite_test",
            extraRootTemplates: ["Main", "RunCheckpointAndRecoverySuite", "BufferCap__Release"]);
        var container = linked.Container!;
        var bufCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var chkBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var galBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var jrnBuf, out _));

        var outVal = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "RunCheckpointAndRecoverySuite"),
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, chkBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, galBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, jrnBuf),
            ]);

        Assert.True(outVal.Left!.AsBool(), $"Checkpoint outVal={outVal}");
        Assert.Equal(3u, outVal.Right!.Left!.AsU32());            // Replayed records 2, 3, 4 above anchor_seq=1!
        Assert.Equal(4UL, outVal.Right!.Right!.Left!.AsU64());    // highest_seq == 4!
        // delta_acc = 20*2 + 30*3 + 40*4 = 40 + 90 + 160 = 290!
        Assert.Equal(290UL, outVal.Right!.Right!.Right!.Left!.AsU64());
        Assert.Equal(1u, outVal.Right!.Right!.Right!.Right!.Left!.AsU32()); // 1 torn record cleanly discarded!
        Assert.Equal((ushort)0x82C4, outVal.Right!.Right!.Right!.Right!.Right!.Left!.AsU16()); // ErrForkConflict!
        Assert.NotEqual(0UL, outVal.Right!.Right!.Right!.Right!.Right!.Right!.AsU64()); // Converged merge digest!
    }

    [Fact]
    public void NativePersistence_CrossGrid_4x4_And_8x8_Determinism_DiskTrim_And_ClockEdgeActor()
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob

            func StagePatternAndTrimReq
                io_buf : mut io.BufferCap
                req_buf : mut io.BufferCap
                disk_cap : mut io.DeviceCap
                clock_cap : mut io.DeviceCap
            yields (u16, u64, u64, u64)
                var w : u64 = 0u64
                w = w.BitOr(other = io_buf.StoreU64(offset = 0u32, value = 0x55AA_33CC_1122_4488u64))
                w = w.BitOr(other = io_buf.StoreU64(offset = 8u32, value = 0xDEAD_BEEF_CAFE_BABEu64))
                let st_trim = hjob.EncodeDiskTrimRequest(trim_req_buf = borrow! req_buf, start_block = 12u64, block_count = 1u32)
                var st : u16 = st_trim
                if w != 0u64 then
                    st = 0x82C7u16
                end
                let (disk_blocks, flush_gen, clock_ticks) = hjob.ExecuteHardwareDiskFlushBarrier(
                    disk_cap = disk_cap,
                    clock_cap = clock_cap)
                let _ = io_buf.Release()
                let _ = req_buf.Release()
                ret (st, disk_blocks, flush_gen, clock_ticks)
            end

            func ReadSectorWord0
                io_buf : mut io.BufferCap
            yields u64
                let w0 = io_buf.LoadU64(offset = 0u32)
                let w1 = io_buf.LoadU64(offset = 8u32)
                let _ = io_buf.Release()
                ret w0.BitOr(other = w1)
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(
            driver,
            driverNamespace: "trim_clock_test",
            extraRootTemplates: ["Main", "StagePatternAndTrimReq", "ReadSectorWord0", "DeviceCap__Release", "BufferCap__Release"]);
        var container = linked.Container!;
        var devCapTag = NativeChipHarness.FindStructTagId(container, "DeviceCap__Release");
        var bufCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");

        (ushort Status, ulong DiskBlocks, ulong FlushGen, ulong ClockTicks, ulong TrimmedWord) ExecuteOnProfile(ChipProfileKind profile)
        {
            var cfg = SimulatorConfig.FromProfile(profile, maxSteps: 5_000_000, enableSpilling: false);
            var sim = new ChipSimulator(container, cfg);
            sim.ClockActor.Advance(42_000UL);
            var bus = new PeripheralBus(sim);
            using var disk = new DiskEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, blockCount: 64);
            var diskDesc = bus.AttachPeripheral(disk);
            Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, diskDesc.DeviceId).PayloadBytes.Span, out var diskCap));
            Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var ioBuf));
            Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var reqBuf, out _));

            var outVal = NativeChipHarness.RunTemplateOnTile0(
                sim,
                NativeChipHarness.FindTemplate(container, "StagePatternAndTrimReq"),
                [
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, ioBuf),
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, reqBuf),
                    NativeChipHarness.BuildDeviceCapArg(sim, devCapTag, disk.ActorId, (ushort)DeviceKind.LocalStorage, CapPermissions.All),
                    NativeChipHarness.BuildDeviceCapArg(sim, devCapTag, DeviceDirectoryEdgeActor.ClockActorId, (ushort)DeviceKind.Clock, CapPermissions.Send | CapPermissions.Read),
                ]);

            var st = outVal.Left!.AsU16();
            var diskBlocks = outVal.Right!.Left!.AsU64();
            var flushGen = outVal.Right!.Right!.Left!.AsU64();
            var clockTicks = outVal.Right!.Right!.Right!.AsU64();

            // Write native-staged pattern to sector 12, then dispatch native-encoded 16-byte DiskTrimRequest!
            Assert.True(bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(ioBuf, 12, 1).Encode()).Succeeded);
            var trimBytes = new byte[DiskTrimRequest.ByteSize];
            Assert.True(bus.Buffers.TryReadComputeBytes(reqBuf, 0, trimBytes, out _));
            Assert.True(bus.Send(diskCap, DiskCommandIds.TrimBlocks, payload: trimBytes).Succeeded);
            Assert.True(bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(ioBuf, 12, 1).Encode()).Succeeded);

            sim.GetTile(0).ResetTileGraph();
            var afterTrim = NativeChipHarness.RunTemplateOnTile0(
                sim,
                NativeChipHarness.FindTemplate(container, "ReadSectorWord0"),
                [NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, ioBuf)]);

            return (st, diskBlocks, flushGen, clockTicks, afterTrim.AsU64());
        }

        var r4x4 = ExecuteOnProfile(ChipProfileKind.CompactTest);
        var r8x8 = ExecuteOnProfile(ChipProfileKind.DesktopNative);

        Assert.Equal((ushort)0, r4x4.Status);
        Assert.Equal(64UL, r4x4.DiskBlocks);
        Assert.True(r4x4.FlushGen >= 1UL);
        Assert.Equal(43_000UL, r4x4.ClockTicks);
        Assert.Equal(0UL, r4x4.TrimmedWord);
        // Bit-for-bit cross-grid determinism between 4x4 CompactTest and 8x8 DesktopNative BSP!
        Assert.Equal(r4x4, r8x8);
    }

    [Fact]
    public void NativeHjobStore_MultiReboot_SuperblockMonotonicity_And_IntegrityHardening_On_8x8_Chip()
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob

            // Boot 1: commits block 1 -> Superblock A (slot 0, commit_seq = 1).
            func Boot1Commit
                idx_buf : mut io.BufferCap
                sb_a_buf : mut io.BufferCap
            yields (u16, u64, u64)
                let store = hjob.NewHjobBlockStore()
                let h1 = hjob.MakeHash256(w0 = 0x1001u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                let (p1, _, _) = store.PutBlock(h = h1, kind = 1u8, payload_len = 64u32, has_child0 = false, child0_hash = hjob.ZeroHash256(), has_child1 = false, child1_hash = hjob.ZeroHash256())
                let (idx_st, _) = store.SerializeIndexToBuffer(idx_buf = borrow! idx_buf)
                let (sb_st, sec, seq, _) = store.PrepareNextSuperblockCommit(sb_buf = borrow! sb_a_buf, signed_root_seq = 1u64, signed_root_hash = h1, delta_anchor_seq = 1u64, flush_gen = 1u64)
                let _ = idx_buf.Release()
                let _ = sb_a_buf.Release()
                ret ((p1.BitOr(other = idx_st)).BitOr(other = sb_st), sec, seq)
            end

            // Boot 2 (cold reboot): restores Superblock A + index, calls RestoreSuperblockState, adds block 2 (referencing block 1),
            // commits -> MUST alternate to Superblock B (slot 1) with commit_seq = 2 (NEVER rolling back to 1)!
            func Boot2RestoreAndCommit
                sb_a_buf : mut io.BufferCap
                sb_b_buf : mut io.BufferCap
                idx_buf : mut io.BufferCap
            yields (u16, u64, u64, u32)
                let (sel_st, slot, sb) = hjob.SelectActiveSuperblock(sb_a_buf = borrow! sb_a_buf, sb_b_buf = borrow! sb_b_buf)
                let store = hjob.NewHjobBlockStore()
                let des_st = store.DeserializeIndexFromBuffer(idx_buf = borrow! idx_buf)
                let rst_st = store.RestoreSuperblockState(chosen_slot = slot, sb = sb)
                let h1 = hjob.MakeHash256(w0 = 0x1001u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                let h2 = hjob.MakeHash256(w0 = 0x2002u64, w1 = 4u64, w2 = 5u64, w3 = 6u64)
                let (p2, _, _) = store.PutBlock(h = h2, kind = 3u8, payload_len = 64u32, has_child0 = true, child0_hash = h1, has_child1 = false, child1_hash = hjob.ZeroHash256())
                let (idx_st, _) = store.SerializeIndexToBuffer(idx_buf = borrow! idx_buf)
                let (sb_st, sec, seq, _) = store.PrepareNextSuperblockCommit(sb_buf = borrow! sb_b_buf, signed_root_seq = 2u64, signed_root_hash = h2, delta_anchor_seq = 2u64, flush_gen = 2u64)
                let cnt = store.BlockCount()
                let _ = sb_a_buf.Release()
                let _ = sb_b_buf.Release()
                let _ = idx_buf.Release()
                let st = ((((sel_st.BitOr(other = des_st)).BitOr(other = rst_st)).BitOr(other = p2)).BitOr(other = idx_st)).BitOr(other = sb_st)
                ret (st, sec, seq, cnt)
            end

            // Boot 3 (cold reboot) + integrity negative controls (child-ref delete block, kind invariants, stage bounds, zero commit_seq, corrupt HIDX).
            func Boot3RecoverAndAuditControls
                sb_a_buf : mut io.BufferCap
                sb_b_buf : mut io.BufferCap
                idx_buf : mut io.BufferCap
                small_buf : mut io.BufferCap
            yields (bool, u8, u64, u32)
                let (sel_st, slot, sb) = hjob.SelectActiveSuperblock(sb_a_buf = borrow! sb_a_buf, sb_b_buf = borrow! sb_b_buf)
                let store = hjob.NewHjobBlockStore()
                let des_st = store.DeserializeIndexFromBuffer(idx_buf = borrow! idx_buf)
                let rst_st = store.RestoreSuperblockState(chosen_slot = slot, sb = sb)
                let h1 = hjob.MakeHash256(w0 = 0x1001u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)

                // Finding #6a: Deleting unpinned h1 while referenced by live parent h2 MUST fail with 0x82C3!
                let st_del_ref = store.DeleteUnpinned(h = h1)

                // Finding #11: MerkleBranch (kind=2) with payload_len > 0 and SignedRoot (kind=6) with child_count == 0 MUST fail!
                let bad_mb = hjob.MakeHjobHeader(kind = 2u8, flags = 0u8, child_count = 1u32, payload_len = 8u32, logical_size = 8u64, schema_tag = 0u32)
                let st_mb = hjob.ValidateHjobHeader(hdr = bad_mb)
                let bad_sr = hjob.MakeHjobHeader(kind = 6u8, flags = 0u8, child_count = 0u32, payload_len = 32u32, logical_size = 32u64, schema_tag = 0u32)
                let st_sr = hjob.ValidateHjobHeader(hdr = bad_sr)

                // Finding #9c: StageHjobEnvelopeForHashAndDisk rejects child_count=1 with has_child0=false AND undersized BufferCap!
                let hdr_c1 = hjob.MakeHjobHeader(kind = 3u8, flags = 0u8, child_count = 1u32, payload_len = 32u32, logical_size = 32u64, schema_tag = 0u32)
                let (st_no_c0, _, _) = hjob.StageHjobEnvelopeForHashAndDisk(sector_buf = borrow! sb_a_buf, hash_in_buf = borrow! sb_b_buf, hdr = hdr_c1, child0 = hjob.ZeroHash256(), has_child0 = false, payload_seed = 1u64)
                let hdr_big = hjob.MakeHjobHeader(kind = 1u8, flags = 0u8, child_count = 0u32, payload_len = 128u32, logical_size = 128u64, schema_tag = 0u32)
                let (st_oob, _, _) = hjob.StageHjobEnvelopeForHashAndDisk(sector_buf = borrow! small_buf, hash_in_buf = borrow! sb_b_buf, hdr = hdr_big, child0 = hjob.ZeroHash256(), has_child0 = false, payload_seed = 1u64)

                // Finding #3: commit_seq == 0 superblock MUST be rejected!
                let zero_sb = hjob.DiskSuperblock with
                    magic = hjob.HdskMagic()
                    version = 1u32
                    commit_seq = 0u64
                    active_blocks = 0u32
                    index_count = 0u32
                    bitmap_lo = 0u64
                    bitmap_hi = 0u64
                    signed_root_seq = 0u64
                    signed_root_hash = hjob.ZeroHash256()
                    delta_anchor_seq = 0u64
                    flush_gen = 0u64
                    crc32 = 0u32
                end
                let (st_zsb, _) = hjob.EncodeSuperblockToBuffer(buf = borrow! sb_a_buf, sb = zero_sb)

                // Finding #6c: Corrupt HIDX slot field (invalid occ=9 + recomputed valid CRC32) MUST be rejected!
                let w_bad_occ = idx_buf.StoreU8(offset = 16u32, value = 9u8)
                var st_bad_idx : u16 = 0u16
                if w_bad_occ == 0u64 then
                    let tot = 16u32 + (16u32 * 56u32)
                    let bad_crc = hjob.ComputeBufferCrc32(buf = borrow! idx_buf, offset = 0u32, length = tot)
                    let w_crc = idx_buf.StoreU32(offset = tot, value = bad_crc)
                    if w_crc == 0u64 then
                        let store2 = hjob.NewHjobBlockStore()
                        st_bad_idx = store2.DeserializeIndexFromBuffer(idx_buf = borrow! idx_buf)
                    end
                end

                let cnt = store.BlockCount()
                let _ = sb_a_buf.Release()
                let _ = sb_b_buf.Release()
                let _ = idx_buf.Release()
                let _ = small_buf.Release()
                let ok1 = ((sel_st == 0u16) and (des_st == 0u16)) and ((rst_st == 0u16) and (st_del_ref == 0x82C3u16))
                let ok2 = ((st_mb == 0x82CAu16) and (st_sr == 0x82CAu16)) and ((st_no_c0 == 0x82CAu16) and (st_oob == 0x82C2u16))
                let ok3 = (st_zsb == 0x82C2u16) and (st_bad_idx == 0x82C2u16)
                ret ((ok1 and ok2) and ok3, slot, sb.commit_seq, cnt)
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(
            driver,
            driverNamespace: "hjob_multireboot_test",
            extraRootTemplates: ["Main", "Boot1Commit", "Boot2RestoreAndCommit", "Boot3RecoverAndAuditControls", "BufferCap__Release"]);
        var container = linked.Container!;
        var bufCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");
        var hdskPath = Path.Combine(Path.GetTempPath(), $"hermjoll_r705_multireboot_{Guid.NewGuid():N}.hdsk");

        try
        {
            // Boot 1 -> writes Superblock A (slot 0, seq=1) + HIDX to .hdsk.
            {
                var sim = new ChipSimulator(container, SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false));
                var bus = new PeripheralBus(sim);
                using var disk = DiskEdgeActor.OpenFile(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, hdskPath, blockCount: 64);
                var dDesc = bus.AttachPeripheral(disk);
                Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dDesc.DeviceId).PayloadBytes.Span, out var diskCap));
                Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var idxBuf));
                Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var sbABuf));

                var b1 = NativeChipHarness.RunTemplateOnTile0(sim, NativeChipHarness.FindTemplate(container, "Boot1Commit"), [
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, idxBuf),
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, sbABuf),
                ]);
                Assert.Equal((ushort)0, b1.Left!.AsU16());
                Assert.Equal(0UL, b1.Right!.Left!.AsU64()); // Sector 0 (Slot A)
                Assert.Equal(1UL, b1.Right!.Right!.AsU64()); // commit_seq = 1
                Assert.True(bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(idxBuf, 2, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(sbABuf, 0, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.FlushBarrier).Succeeded);
            }

            // Boot 2 (cold reboot) -> restores state, adds block 2, writes Superblock B (slot 1, seq=2)!
            {
                var sim = new ChipSimulator(container, SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false));
                var bus = new PeripheralBus(sim);
                using var disk = DiskEdgeActor.OpenFile(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, hdskPath, blockCount: 64);
                var dDesc = bus.AttachPeripheral(disk);
                Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dDesc.DeviceId).PayloadBytes.Span, out var diskCap));
                Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var sbABuf));
                Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var sbBBuf));
                Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var idxBuf));

                Assert.True(bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(sbABuf, 0, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(sbBBuf, 1, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(idxBuf, 2, 1).Encode()).Succeeded);

                var b2 = NativeChipHarness.RunTemplateOnTile0(sim, NativeChipHarness.FindTemplate(container, "Boot2RestoreAndCommit"), [
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, sbABuf),
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, sbBBuf),
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, idxBuf),
                ]);
                Assert.Equal((ushort)0, b2.Left!.AsU16());
                Assert.Equal(1UL, b2.Right!.Left!.AsU64());        // Alternated to Sector 1 (Slot B)!
                Assert.Equal(2UL, b2.Right!.Right!.Left!.AsU64()); // Monotonic commit_seq = 2!
                Assert.Equal(2u, b2.Right!.Right!.Right!.AsU32()); // 2 blocks!
                Assert.True(bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(idxBuf, 2, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(sbBBuf, 1, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.FlushBarrier).Succeeded);
            }

            // Boot 3 (cold reboot) -> recovers Slot B commit_seq == 2 + executes all integrity negative controls!
            {
                var sim = new ChipSimulator(container, SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false));
                var bus = new PeripheralBus(sim);
                using var disk = DiskEdgeActor.OpenFile(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, hdskPath, blockCount: 64);
                var dDesc = bus.AttachPeripheral(disk);
                Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dDesc.DeviceId).PayloadBytes.Span, out var diskCap));
                Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var sbABuf));
                Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var sbBBuf));
                Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, DiskEdgeActor.BlockSize).PayloadBytes.Span, out var idxBuf));
                Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var smallBuf, out _));

                Assert.True(bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(sbABuf, 0, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(sbBBuf, 1, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(idxBuf, 2, 1).Encode()).Succeeded);

                var b3 = NativeChipHarness.RunTemplateOnTile0(sim, NativeChipHarness.FindTemplate(container, "Boot3RecoverAndAuditControls"), [
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, sbABuf),
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, sbBBuf),
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, idxBuf),
                    NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, smallBuf),
                ]);
                Assert.True(b3.Left!.AsBool(), $"Boot3 outVal={b3}");
                Assert.Equal((byte)1, b3.Right!.Left!.AsU8());        // Slot B selected!
                Assert.Equal(2UL, b3.Right!.Right!.Left!.AsU64());    // Monotonic commit_seq == 2!
                Assert.Equal(2u, b3.Right!.Right!.Right!.AsU32());    // Both blocks intact!
            }
        }
        finally
        {
            if (File.Exists(hdskPath))
            {
                File.Delete(hdskPath);
            }
        }
    }

    [Fact]
    public void NativePersistence_AuditHardening_S3FifoMainProtection_AntiRollbackOver16_And_ForkPreservation()
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob
            import persist/s3fifo_cache as s3
            import persist/checkpoint as chk

            func RunAuditHardening
                jrn_buf : mut io.BufferCap
            yields (bool, u16, u16, u16, u64)
                // 1. Finding #5: Small-queue pinned exhaustion MUST NOT wipe Main entries, and failed Ghost hit MUST NOT consume Ghost!
                let c = s3.NewS3FifoCache(max_total_bytes = 6144u32, max_small_bytes = 2048u32, ghost_cap = 8)
                // Put unpinned block in Main (key=500, 1024B).
                let (_, _, _) = c.Insert(key = 500u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = false, is_dirty = false)
                // Put key=1 in Small, evict it to Ghost by flooding 2 pinned Small items (keys 10, 11 = 2048B = full Small quota!).
                let (_, _, _) = c.Insert(key = 1u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = false, is_dirty = false)
                let (_, _, _) = c.Insert(key = 10u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = true, is_dirty = false)
                let (_, _, _) = c.Insert(key = 11u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = true, is_dirty = false)
                // Total is 3072B <= 6144B, Small is 2048B (both pinned!). Inserting new Small item key=12 MUST fail 0x82C3 WITHOUT evicting Main key=500!
                let (st_small_full, _, _) = c.Insert(key = 12u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = false, is_dirty = false)
                let main_survived_small_pin = c.Contains(key = 500u64)

                // Now fill Main with pinned entries to exhaust total budget, then try Ghost key=1 -> MUST fail 0x82C3 AND preserve ghost_len == 1!
                let _ = c.SetPinned(key = 500u64, pin_flag = true)
                let (_, _, _) = c.Insert(key = 501u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = true, is_dirty = false)
                let (_, _, _) = c.Insert(key = 502u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = true, is_dirty = false)
                let (_, _, _) = c.Insert(key = 503u64, byte_len = 1024u32, kind = 4u8, tier = s3.TierT1Ram(), is_pinned = true, is_dirty = false)
                let g_before_fail = c.GhostLen()
                let (st_ghost_fail, _, was_gh_fail) = c.Insert(key = 1u64, byte_len = 1024u32, kind = 1u8, tier = s3.TierT2Disk(), is_pinned = false, is_dirty = false)
                let g_after_fail = c.GhostLen()
                let s3_ok = ((st_small_full == 0x82C3u16) and main_survived_small_pin) and (((st_ghost_fail == 0x82C3u16) and (not was_gh_fail)) and ((g_before_fail == 1) and (g_after_fail == 1)))

                // 2. Finding #4: SignedRootTimeline > 16 commits anti-rollback floor + full 256-bit hash + active fork preservation!
                let tl = chk.NewSignedRootTimeline()
                var r : u64 = 1u64
                while r <= 20u64 do
                    let rh = hjob.MakeHash256(w0 = 0x1000u64.AddWrap(other = r), w1 = r, w2 = 7u64, w3 = 9u64)
                    let (_, _) = tl.CommitLocalRevision(new_root_hash = rh, state_hash_w0 = r, delta_anchor_seq = r)
                    r = r.AddWrap(other = 1u64)
                end
                // min_retained_seq MUST be 5 (revisions 5..20 retained); replaying evicted seq=1 OR seq=0 MUST reject with 0x82C1 (NO fork DoS)!
                let min_ret = tl.MinRetainedSeq()
                let stale_h1 = hjob.MakeHash256(w0 = 0x1001u64, w1 = 1u64, w2 = 7u64, w3 = 9u64)
                let st_stale_replay = tl.IngestRemoteSignedRoot(remote_seq = 1u64, remote_root_hash = stale_h1, remote_parent_hash = hjob.ZeroHash256(), remote_state_w0 = 1u64, sig_verified = true)
                let st_seq0 = tl.IngestRemoteSignedRoot(remote_seq = 0u64, remote_root_hash = stale_h1, remote_parent_hash = hjob.ZeroHash256(), remote_state_w0 = 1u64, sig_verified = true)
                let not_conflicted_after_stale = not tl.IsConflicted()

                // Full 256-bit hash check: same w0 as head (0x1014) but different w1 MUST NOT be treated as idempotent duplicate -> ForkConflict (0x82C4)!
                let fork_a = hjob.MakeHash256(w0 = 0x1014u64, w1 = 999u64, w2 = 7u64, w3 = 9u64)
                let st_fork1 = tl.IngestRemoteSignedRoot(remote_seq = 20u64, remote_root_hash = fork_a, remote_parent_hash = hjob.ZeroHash256(), remote_state_w0 = 999u64, sig_verified = true)
                // Second distinct fork MUST fail closed with ErrForkAlreadyActive (0x82CC) without overwriting fork_a!
                let fork_b = hjob.MakeHash256(w0 = 0xEEEEu64, w1 = 888u64, w2 = 7u64, w3 = 9u64)
                let st_fork2 = tl.IngestRemoteSignedRoot(remote_seq = 20u64, remote_root_hash = fork_b, remote_parent_hash = hjob.ZeroHash256(), remote_state_w0 = 888u64, sig_verified = true)
                let fork_a_preserved = tl.CurrentForkHashW0() == 0x1014u64

                // 3. Finding #12b: HDLT record with corrupted flags_and_len != 4 (even with valid CRC!) MUST be discarded as torn!
                let _ = chk.WriteDeltaRecordToBuffer(buf = borrow! jrn_buf, slot_idx = 0u32, compartment_id = 7u64, log_seq = 2u64, event_val = 55u32)
                let w_fl = jrn_buf.StoreU32(offset = 4u32, value = 0x0001_0004u32)
                var hdlt_torn_ok : bool = false
                if w_fl == 0u64 then
                    let c_new = hjob.ComputeBufferCrc32(buf = borrow! jrn_buf, offset = 0u32, length = 28u32)
                    let w_cr = jrn_buf.StoreU32(offset = 28u32, value = c_new)
                    if w_cr == 0u64 then
                        let (rp, _, _, tc) = chk.ReplayDeltaJournalFromBuffer(buf = borrow! jrn_buf, max_slots = 4u32, anchor_seq = 1u64)
                        hdlt_torn_ok = (rp == 0u32) and (tc == 1u32)
                    end
                end

                let _ = jrn_buf.Release()
                let tl_ok = ((min_ret == 5u64) and not_conflicted_after_stale) and ((st_seq0 == 0x82C1u16) and fork_a_preserved)
                ret ((s3_ok and tl_ok) and hdlt_torn_ok, st_stale_replay, st_fork1, st_fork2, min_ret)
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativePersistenceCatalog.CompileAndLinkWithPersistence(
            driver,
            driverNamespace: "persist_audit_test",
            extraRootTemplates: ["Main", "RunAuditHardening", "BufferCap__Release"]);
        var container = linked.Container!;
        var bufCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");
        var sim = new ChipSimulator(container, SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false));
        var bus = new PeripheralBus(sim);
        Assert.True(bus.Buffers.TryAllocate(0, 1024, CapPermissions.Read | CapPermissions.Write, 65536, out var jrnBuf, out _));

        var outVal = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "RunAuditHardening"),
            [NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, jrnBuf)]);

        Assert.True(outVal.Left!.AsBool(), $"PersistAudit outVal={outVal}");
        Assert.Equal((ushort)0x82C1, outVal.Right!.Left!.AsU16());          // Stale >16 replay rejected!
        Assert.Equal((ushort)0x82C4, outVal.Right!.Right!.Left!.AsU16());   // Full 256-bit divergence -> ForkConflict!
        Assert.Equal((ushort)0x82CC, outVal.Right!.Right!.Right!.Left!.AsU16()); // Second fork -> ErrForkAlreadyActive!
        Assert.Equal(5UL, outVal.Right!.Right!.Right!.Right!.AsU64());      // min_retained_seq == 5!
    }
}
