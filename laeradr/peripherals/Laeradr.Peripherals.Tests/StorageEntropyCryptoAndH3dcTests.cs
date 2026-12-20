using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;
using Xunit;

namespace Laeradr.Peripherals.Tests;

public sealed class StorageEntropyCryptoAndH3dcTests
{
    private static LaeradrContainer MakeContainer(ImmutableArray<NetTemplate> templates)
    {
        var hashed = templates
            .Select(static t => t with { ContentHash = LbcCodec.ComputeTemplateHash(t) })
            .ToImmutableArray();
        return new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], hashed, [], 0);
    }

    [Fact]
    public void PeripheralBus_LiveBridge_ExtMemBufferCap_And_PushedEventToTileMergeMailbox()
    {
        var extTpl = new NetTemplate(
            "ext_store_u32",
            ContentHash.Zero,
            RootPortCount: 3,
            SeamMetadata.Default,
            [NodeDescriptor.ExtMem(ExtMemOp.StoreU32)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                new Wire(PortRef.Root(2), PortRef.Node(0, PortSlot.Aux1)),
            ],
            []);

        var sim = new ChipSimulator(MakeContainer([extTpl]), new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        var bus = new PeripheralBus(sim);

        // 1. Allocate a real BufferCap in PeripheralBus.Buffers and write to it directly from Tile 0 via EXT_MEM!
        Assert.True(bus.Buffers.TryAllocate(0, 256, CapPermissions.Read | CapPermissions.Write, 4096, out var bufCap, out _));
        var tile0 = sim.GetTile(0);
        var capSlot = sim.CreateBufferCapability(0, bufCap.BufferId, bufCap.Generation, bufCap.Permissions);
        var offSlot = tile0.AllocateImmU32Node(12);
        var descPair = tile0.AllocateCombNode(0);
        tile0.LinkPorts(PortValue.FromSlot(descPair, PortSlot.Aux0), PortValue.FromSlot(capSlot, PortSlot.Principal));
        tile0.LinkPorts(PortValue.FromSlot(descPair, PortSlot.Aux1), PortValue.FromSlot(offSlot, PortSlot.Principal));
        var valSlot = tile0.AllocateImmU32Node(0x1357_9BDFu);
        tile0.LoadTemplateWithRoots(
            0,
            [PortValue.FromSlot(descPair, PortSlot.Principal), PortValue.FromSlot(valSlot, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel();
        Assert.True(res.ReachedNormalForm);
        Assert.Equal(SimValueKind.Singleton, res.NormalForm.Kind);

        Assert.True(bus.Buffers.TryGetComputeSpan(bufCap, requireWrite: false, out var span, out _));
        Assert.Equal(0x1357_9BDFu, BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(12, 4)));

        // Free buffer -> subsequent tile EXT_MEM fails closed with ERR(Revoked)!
        Assert.True(bus.Buffers.TryFree(bufCap, 0, out _));
        var capSlot2 = sim.CreateBufferCapability(0, bufCap.BufferId, bufCap.Generation, bufCap.Permissions);
        var offSlot2 = tile0.AllocateImmU32Node(12);
        var descPair2 = tile0.AllocateCombNode(0);
        tile0.LinkPorts(PortValue.FromSlot(descPair2, PortSlot.Aux0), PortValue.FromSlot(capSlot2, PortSlot.Principal));
        tile0.LinkPorts(PortValue.FromSlot(descPair2, PortSlot.Aux1), PortValue.FromSlot(offSlot2, PortSlot.Principal));
        var valSlot2 = tile0.AllocateImmU32Node(1);
        tile0.LoadTemplateWithRoots(
            0,
            [PortValue.FromSlot(descPair2, PortSlot.Principal), PortValue.FromSlot(valSlot2, PortSlot.Principal), PortValue.FromRoot(1)]);
        sim.RunParallel();
        Assert.Equal(ErrCodes.Revoked, sim.ReadRootValue(1, 0).AsErrorCode());

        // 2. Wire a native ChipSimulator actor MERGE mailbox on Tile 1 and subscribe it to KeyboardEdgeActor!
        var keyboard = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), sim.ClockActor);
        var kbDesc = bus.AttachPeripheral(keyboard);
        var kbClaim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, kbDesc.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(kbClaim.PayloadBytes.Span, out var kbCap));

        var tile1 = sim.GetTile(1);
        var mergeSlot = tile1.AllocateMergeNode();
        tile1.LinkPorts(PortValue.FromSlot(mergeSlot, PortSlot.Aux0), PortValue.FromRoot(0));
        const uint nativeActorId = 90_001;
        var actorEntry = sim.RegisterActor(nativeActorId, hostTileId: 1);
        Assert.True(sim.AttachActorMailbox(nativeActorId, mergeSlot));

        // Subscribe WITHOUT registering a C# SinkMailbox — purely native on-chip actor sink!
        var nativeSinkCap = new CapabilityToken(nativeActorId, actorEntry.Generation, CapPermissions.Send | CapPermissions.Receive, IsCapabilityTagged: true);
        Assert.True(bus.Send(kbCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 4), nativeSinkCap.ToBytes()).Succeeded);

        // Inject physical key press -> pushed into ChipSimulator -> delivered to Tile 1 MERGE mailbox!
        keyboard.InjectKeyEvent(hidUsage: 0x04, action: KeyAction.Down, modifiers: KeyModifiers.None, utf8Codepoint: 'a');
        var pushRes = sim.RunParallel();
        Assert.True(pushRes.ReachedNormalForm);

        var delivered = sim.ReadRootValue(0, tileId: 1);
        Assert.Equal(SimValueKind.Comb, delivered.Kind);
        Assert.Equal((uint)InputEventKinds.KeyEvent, delivered.Left!.AsU32());
        Assert.Equal(1UL, delivered.Right!.Left!.AsU64()); // EventSequence == 1
        Assert.Equal(SimValueKind.Chunk, delivered.Right.Right!.Kind);
        var decodedKey = KeyEvent.Decode(delivered.Right.Right.ChunkBytes.AsSpan()[..(int)delivered.Right.Right.RawScalar]);
        Assert.Equal((ushort)0x04, decodedKey.HidUsage);
        Assert.Equal((uint)'a', decodedKey.Utf8Codepoint);
    }

    [Fact]
    public void DiskEdgeActor_InMemoryAndFileBackedPersistence_And_NegativeControls()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"hermjoll_r702_{Guid.NewGuid():N}.hdsk");
        try
        {
            // 1. Cold-boot persistence test over raw .hdsk file!
            var pattern = new byte[DiskEdgeActor.BlockSize * 2];
            for (var i = 0; i < pattern.Length; i++)
            {
                pattern[i] = (byte)((i * 37 + 13) & 0xFF);
            }

            {
                var clock = new ClockEdgeActor();
                var bus = new PeripheralBus(new ActorDirectory(), clock);
                using var disk = DiskEdgeActor.OpenFile(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, tempFile, blockCount: 64);
                var desc = bus.AttachPeripheral(disk);
                Assert.Equal(DeviceKind.LocalStorage, desc.DeviceKind);
                var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc.DeviceId);
                Assert.True(CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var diskCap));

                var infoResp = bus.Send(diskCap, DiskCommandIds.GetDiskInfo);
                Assert.True(infoResp.Succeeded);
                var info = DiskInfo.Decode(infoResp.PayloadBytes.Span);
                Assert.Equal(DiskEdgeActor.BlockSize, info.BlockSize);
                Assert.Equal(64UL, info.BlockCount);
                Assert.True(info.Features.HasFlag(DiskFeatures.FileBacked));

                var alloc = bus.Send(diskCap, DiskCommandIds.AllocBuffer, argument: DiskEdgeActor.BlockSize * 2);
                Assert.True(alloc.Succeeded);
                Assert.True(BufferCap.TryReadFrom(alloc.PayloadBytes.Span, out var dmaBuf));
                Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 0, pattern, out _));

                var writeResp = bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(dmaBuf, StartBlock: 5, BlockCount: 2).Encode());
                Assert.True(writeResp.Succeeded);
                Assert.Equal(DiskEdgeActor.BlockSize * 2UL, writeResp.ScalarResult);

                var flushResp = bus.Send(diskCap, DiskCommandIds.FlushBarrier);
                Assert.True(flushResp.Succeeded);
                Assert.Equal(1UL, flushResp.ScalarResult);
            }

            // Cold restart: brand-new PeripheralBus + brand-new DiskEdgeActor opening the same .hdsk!
            {
                var faults = new DeterministicFaultInjector();
                var clock = new ClockEdgeActor();
                var bus = new PeripheralBus(new ActorDirectory(), clock, faults);
                using var disk = DiskEdgeActor.OpenFile(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, tempFile, blockCount: 64);
                var desc = bus.AttachPeripheral(disk);
                Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc.DeviceId).PayloadBytes.Span, out var diskCap));

                Assert.True(BufferCap.TryReadFrom(bus.Send(diskCap, DiskCommandIds.AllocBuffer, argument: DiskEdgeActor.BlockSize * 2).PayloadBytes.Span, out var readBuf));
                var readResp = bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(readBuf, StartBlock: 5, BlockCount: 2).Encode());
                Assert.True(readResp.Succeeded);
                var actual = new byte[pattern.Length];
                Assert.True(bus.Buffers.TryReadComputeBytes(readBuf, 0, actual, out _));
                Assert.Equal(pattern, actual);

                // Trim block 5 -> reads back all zeros while block 6 stays intact!
                Assert.True(bus.Send(diskCap, DiskCommandIds.TrimBlocks, payload: new DiskTrimRequest(5, 1).Encode()).Succeeded);
                Assert.True(bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(readBuf, StartBlock: 5, BlockCount: 2).Encode()).Succeeded);
                Assert.True(bus.Buffers.TryReadComputeBytes(readBuf, 0, actual, out _));
                Assert.All(actual[..(int)DiskEdgeActor.BlockSize], static b => Assert.Equal((byte)0, b));
                Assert.Equal(pattern[(int)DiskEdgeActor.BlockSize..], actual[(int)DiskEdgeActor.BlockSize..]);

                // Negative controls: OOB block, BufferFault, PermissionDenied, SimulatedIoErrorCode, Revoked BufferCap!
                Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(readBuf, StartBlock: 63, BlockCount: 2).Encode()).ErrorCode);
                Assert.Equal(HardwareErrorCodes.BufferFault, bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(readBuf, StartBlock: 0, BlockCount: 2, BufferOffset: 64).Encode()).ErrorCode);
                var roCap = diskCap.Attenuate(CapPermissions.Send | CapPermissions.Read);
                Assert.Equal(HardwareErrorCodes.PermissionDenied, bus.Send(roCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(readBuf, StartBlock: 0, BlockCount: 1).Encode()).ErrorCode);

                disk.SimulatedIoErrorCode = HardwareErrorCodes.DeviceReset;
                Assert.Equal(HardwareErrorCodes.DeviceReset, bus.Send(diskCap, DiskCommandIds.FlushBarrier).ErrorCode);
                disk.SimulatedIoErrorCode = null;

                Assert.True(bus.Send(diskCap, DiskCommandIds.FreeBuffer, payload: readBuf.ToBytes()).Succeeded);
                Assert.Equal(HardwareErrorCodes.Revoked, bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(readBuf, StartBlock: 0, BlockCount: 1).Encode()).ErrorCode);
            }
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void EntropyEdgeActor_InlineDmaReplayDeterminism_And_NegativeControls()
    {
        var clock = new ClockEdgeActor();
        var bus1 = new PeripheralBus(new ActorDirectory(), clock);
        var entropy1 = new EntropyEdgeActor(bus1.Directory.AllocatePeripheralActorId(), bus1.Buffers, deterministicSeed: 0x1234_5678_9ABC_DEF0UL);
        var desc1 = bus1.AttachPeripheral(entropy1);
        Assert.Equal(DeviceKind.Entropy, desc1.DeviceKind);
        Assert.True(CapabilityToken.TryReadFrom(bus1.Send(bus1.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc1.DeviceId).PayloadBytes.Span, out var entCap1));

        var info = EntropyInfo.Decode(bus1.Send(entCap1, EntropyCommandIds.GetEntropyInfo).PayloadBytes.Span);
        Assert.Equal(EntropyEdgeActor.MaxRequestBytes, info.MaxRequestBytes);
        Assert.True(info.Features.HasFlag(EntropyFeatures.DeterministicSeededTest));

        // Inline request
        var r1 = bus1.Send(entCap1, EntropyCommandIds.GetRandomBytes, argument: 64);
        Assert.True(r1.Succeeded);
        Assert.Equal(64UL, r1.ScalarResult);
        Assert.Equal(64, r1.PayloadBytes.Length);

        // DMA BufferCap request
        Assert.True(BufferCap.TryReadFrom(bus1.Send(entCap1, EntropyCommandIds.AllocBuffer, argument: 256).PayloadBytes.Span, out var entBuf));
        var rDma = bus1.Send(entCap1, EntropyCommandIds.GetRandomBytes, payload: new EntropyDmaRequest(entBuf, ByteOffset: 16, ByteCount: 32).Encode());
        Assert.True(rDma.Succeeded);
        var fromBuf = new byte[32];
        Assert.True(bus1.Buffers.TryReadComputeBytes(entBuf, 16, fromBuf, out _));
        Assert.Equal(rDma.PayloadBytes.ToArray(), fromBuf);

        // Negative controls: > 4096, 0, revoked BufferCap
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus1.Send(entCap1, EntropyCommandIds.GetRandomBytes, argument: 0).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus1.Send(entCap1, EntropyCommandIds.GetRandomBytes, argument: 4097).ErrorCode);
        Assert.True(bus1.Send(entCap1, EntropyCommandIds.FreeBuffer, payload: entBuf.ToBytes()).Succeeded);
        Assert.Equal(HardwareErrorCodes.Revoked, bus1.Send(entCap1, EntropyCommandIds.GetRandomBytes, payload: new EntropyDmaRequest(entBuf, 0, 16).Encode()).ErrorCode);

        // Replay determinism: replay bus1's IoReply log on a bus backed by real OS CSPRNG -> MUST return identical bytes!
        var replayLog = bus1.ExportReplayLog();
        var busReplay = new PeripheralBus(new ActorDirectory(), new ClockEdgeActor(), replayInput: replayLog);
        var entropyLive = new EntropyEdgeActor(busReplay.Directory.AllocatePeripheralActorId(), busReplay.Buffers, deterministicSeed: null);
        var descR = busReplay.AttachPeripheral(entropyLive);
        Assert.True(CapabilityToken.TryReadFrom(busReplay.Send(busReplay.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, descR.DeviceId).PayloadBytes.Span, out var entCapR));
        busReplay.Send(entCapR, EntropyCommandIds.GetEntropyInfo);
        var replayed = busReplay.Send(entCapR, EntropyCommandIds.GetRandomBytes, argument: 64);
        Assert.True(replayed.Succeeded);
        Assert.Equal(r1.PayloadBytes.ToArray(), replayed.PayloadBytes.ToArray());
    }

    [Fact]
    public void CryptoEdgeActor_AllPrimitivesRoundTrip_DmaAndInline_NegativeControls_AndReplay()
    {
        var seededGen = new DigestRandomGenerator(new Org.BouncyCastle.Crypto.Digests.Sha256Digest());
        seededGen.AddSeedMaterial(unchecked((long)0xCAFEBABE_DEADBEEFL));
        var seededRng = new SecureRandom(seededGen);

        var bus = new PeripheralBus(new ActorDirectory(), new ClockEdgeActor());
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: seededRng);
        var desc = bus.AttachPeripheral(crypto);
        Assert.Equal(DeviceKind.CryptoEngine, desc.DeviceKind);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc.DeviceId).PayloadBytes.Span, out var cap));

        // 0. GetCryptoInfo
        var info = CryptoInfo.Decode(bus.Send(cap, CryptoCommandIds.GetCryptoInfo).PayloadBytes.Span);
        Assert.Equal(CryptoAlgorithmMask.All, info.SupportedAlgorithms);

        // 1. SHA-256 (inline + BufferCap DMA)
        var msg = "Hermjoll native self-hosted OS"u8.ToArray();
        var expectedHash = SHA256.HashData(msg);
        var shaInline = bus.Send(cap, CryptoCommandIds.Sha256, CryptoDispatchMode.Inline, msg);
        Assert.True(shaInline.Succeeded);
        Assert.Equal(expectedHash, shaInline.PayloadBytes.ToArray());

        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, CryptoCommandIds.AllocBuffer, argument: 4096).PayloadBytes.Span, out var inBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cap, CryptoCommandIds.AllocBuffer, argument: 4096).PayloadBytes.Span, out var outBuf));
        Assert.True(bus.Buffers.TryWriteComputeBytes(inBuf, 0, msg, out _));
        var shaDma = bus.Send(cap, CryptoCommandIds.Sha256, CryptoDispatchMode.DmaBuffers, new CryptoDmaEnvelope(inBuf, 0, (uint)msg.Length, outBuf, 0, 64).Encode());
        Assert.True(shaDma.Succeeded);
        var dmaHash = new byte[32];
        Assert.True(bus.Buffers.TryReadComputeBytes(outBuf, 0, dmaHash, out _));
        Assert.Equal(expectedHash, dmaHash);

        // 2. ChaCha20-Poly1305 Seal / Open + tamper negative control
        var key = Enumerable.Range(0, 32).Select(static i => (byte)(i + 1)).ToArray();
        var nonce = Enumerable.Range(0, 12).Select(static i => (byte)(i + 100)).ToArray();
        var aad = "header-aad"u8.ToArray();
        var sealResp = bus.Send(cap, CryptoCommandIds.ChaCha20Poly1305Seal, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeChaChaSeal(key, nonce, aad, msg));
        Assert.True(sealResp.Succeeded);
        var sealedBytes = sealResp.PayloadBytes.ToArray();
        var ct = sealedBytes[..msg.Length];
        var tag = sealedBytes[msg.Length..];

        var openResp = bus.Send(cap, CryptoCommandIds.ChaCha20Poly1305Open, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeChaChaOpen(key, nonce, aad, ct, tag));
        Assert.True(openResp.Succeeded);
        Assert.Equal(msg, openResp.PayloadBytes.ToArray());

        // Flip 1 bit in tag -> MUST fail closed!
        var badTag = (byte[])tag.Clone();
        badTag[0] ^= 0x01;
        var badOpen = bus.Send(cap, CryptoCommandIds.ChaCha20Poly1305Open, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeChaChaOpen(key, nonce, aad, ct, badTag));
        Assert.False(badOpen.Succeeded);
        Assert.Equal(HardwareErrorCodes.ContractViolation, badOpen.ErrorCode);

        // 3. Ed25519 Keygen / Sign / Verify + tamper negative control
        var edKeyResp = bus.Send(cap, CryptoCommandIds.Ed25519Keygen);
        Assert.True(edKeyResp.Succeeded);
        var edPub = edKeyResp.PayloadBytes.Span[..32].ToArray();
        var edPriv = edKeyResp.PayloadBytes.Span[32..64].ToArray();
        var edSigResp = bus.Send(cap, CryptoCommandIds.Ed25519Sign, payload: CryptoWireCodec.EncodeEd25519Sign(edPriv, msg));
        Assert.True(edSigResp.Succeeded);
        Assert.Equal(1UL, bus.Send(cap, CryptoCommandIds.Ed25519Verify, payload: CryptoWireCodec.EncodeEd25519Verify(edPub, edSigResp.PayloadBytes.Span, msg)).ScalarResult);
        var tamperedMsg = (byte[])msg.Clone();
        tamperedMsg[0] ^= 0xFF;
        Assert.Equal(0UL, bus.Send(cap, CryptoCommandIds.Ed25519Verify, payload: CryptoWireCodec.EncodeEd25519Verify(edPub, edSigResp.PayloadBytes.Span, tamperedMsg)).ScalarResult);

        // 4. X25519 Keygen / DH + low-order all-zero rejection
        var xA = bus.Send(cap, CryptoCommandIds.X25519Keygen).PayloadBytes.ToArray();
        var xB = bus.Send(cap, CryptoCommandIds.X25519Keygen).PayloadBytes.ToArray();
        var ssAB = bus.Send(cap, CryptoCommandIds.X25519Dh, payload: CryptoWireCodec.EncodeX25519Dh(xA.AsSpan(32, 32), xB.AsSpan(0, 32)));
        var ssBA = bus.Send(cap, CryptoCommandIds.X25519Dh, payload: CryptoWireCodec.EncodeX25519Dh(xB.AsSpan(32, 32), xA.AsSpan(0, 32)));
        Assert.True(ssAB.Succeeded && ssBA.Succeeded);
        Assert.Equal(ssAB.PayloadBytes.ToArray(), ssBA.PayloadBytes.ToArray());
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, CryptoCommandIds.X25519Dh, payload: CryptoWireCodec.EncodeX25519Dh(xA.AsSpan(32, 32), new byte[32])).ErrorCode);

        // 5. FIPS 203 ML-KEM-768 Keygen / Encap / Decap
        var kemKeysResp = bus.Send(cap, CryptoCommandIds.MlKem768Keygen);
        Assert.True(kemKeysResp.Succeeded);
        var (kemPub, kemPriv) = CryptoWireCodec.DecodeLengthPrefixedKeyPair(kemKeysResp.PayloadBytes.Span);
        Assert.Equal(CryptoWireCodec.MlKem768PublicKeyLength, kemPub.Length);
        var encapResp = bus.Send(cap, CryptoCommandIds.MlKem768Encap, payload: kemPub);
        Assert.True(encapResp.Succeeded);
        var kemCt = encapResp.PayloadBytes.Span[..CryptoWireCodec.MlKem768CiphertextLength].ToArray();
        var kemSharedSender = encapResp.PayloadBytes.Span[CryptoWireCodec.MlKem768CiphertextLength..].ToArray();
        var decapResp = bus.Send(cap, CryptoCommandIds.MlKem768Decap, payload: CryptoWireCodec.EncodeMlKem768Decap(kemPriv, kemCt));
        Assert.True(decapResp.Succeeded);
        Assert.Equal(kemSharedSender, decapResp.PayloadBytes.ToArray());

        // 6. FIPS 204 ML-DSA-65 Keygen / Sign / Verify + tamper negative control
        var dsaKeysResp = bus.Send(cap, CryptoCommandIds.MlDsa65Keygen);
        Assert.True(dsaKeysResp.Succeeded);
        var (dsaPub, dsaPriv) = CryptoWireCodec.DecodeLengthPrefixedKeyPair(dsaKeysResp.PayloadBytes.Span);
        var dsaSigResp = bus.Send(cap, CryptoCommandIds.MlDsa65Sign, payload: CryptoWireCodec.EncodeMlDsa65Sign(dsaPriv, msg));
        Assert.True(dsaSigResp.Succeeded);
        Assert.Equal(CryptoWireCodec.MlDsa65SignatureLength, dsaSigResp.PayloadBytes.Length);
        Assert.Equal(1UL, bus.Send(cap, CryptoCommandIds.MlDsa65Verify, payload: CryptoWireCodec.EncodeMlDsa65Verify(dsaPub, dsaSigResp.PayloadBytes.Span, msg)).ScalarResult);
        Assert.Equal(0UL, bus.Send(cap, CryptoCommandIds.MlDsa65Verify, payload: CryptoWireCodec.EncodeMlDsa65Verify(dsaPub, dsaSigResp.PayloadBytes.Span, tamperedMsg)).ScalarResult);

        // 7. RFC 9106 Argon2id Derive (deterministic!) + bad params negative control
        var salt = Encoding.UTF8.GetBytes("0123456789ABCDEF");
        var pass = Encoding.UTF8.GetBytes("correct-horse-battery-staple");
        var argonReq = CryptoWireCodec.EncodeArgon2idDerive(memoryKiB: 512, iterations: 2, parallelism: 1, outputLength: 32, salt, pass);
        var k1 = bus.Send(cap, CryptoCommandIds.Argon2idDerive, payload: argonReq);
        var k2 = bus.Send(cap, CryptoCommandIds.Argon2idDerive, payload: argonReq);
        Assert.True(k1.Succeeded && k2.Succeeded);
        Assert.Equal(32, k1.PayloadBytes.Length);
        Assert.Equal(k1.PayloadBytes.ToArray(), k2.PayloadBytes.ToArray());
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, CryptoCommandIds.Argon2idDerive, payload: CryptoWireCodec.EncodeArgon2idDerive(16, 2, 1, 32, salt, pass)).ErrorCode);

        // 8. Permission & Revoked BufferCap negative controls
        var roCap = cap.Attenuate(CapPermissions.Send | CapPermissions.Read);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, bus.Send(roCap, CryptoCommandIds.Ed25519Sign, payload: CryptoWireCodec.EncodeEd25519Sign(edPriv, msg)).ErrorCode);
        Assert.True(bus.Send(cap, CryptoCommandIds.FreeBuffer, payload: inBuf.ToBytes()).Succeeded);
        Assert.Equal(HardwareErrorCodes.Revoked, bus.Send(cap, CryptoCommandIds.Sha256, CryptoDispatchMode.DmaBuffers, new CryptoDmaEnvelope(inBuf, 0, 8, outBuf, 0, 32).Encode()).ErrorCode);
    }

    [Fact]
    public void DisplayEdgeActor_SubmitCommandList_H3dcV1RasterizesAllOpcodes_AndFailsClosedOnInvalidInput()
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var display = new DisplayEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            clock,
            features: DisplayFeatures.DirtyRect
                | DisplayFeatures.Mailbox
                | DisplayFeatures.CommandList
                | DisplayFeatures.DynamicResize);
        var desc = bus.AttachPeripheral(display);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc.DeviceId).PayloadBytes.Span, out var dispCap));

        var info = DisplayInfo.Decode(bus.Send(dispCap, DisplayCommandIds.GetDisplayInfo).PayloadBytes.Span);
        Assert.True(info.Features.HasFlag(DisplayFeatures.CommandList));
        Assert.Equal(H3dcEdgeRasterizer.SchemaVersion, info.CmdSchemaVersion);

        Assert.True(bus.Send(dispCap, DisplayCommandIds.SetMode, payload: new SetModeRequest(128, 96, 60_000, PixelFormat.Rgba8888Srgb).Encode()).Succeeded);
        var stride = DisplayMode.ComputeAlignedStride(128, PixelFormat.Rgba8888Srgb);

        Assert.True(BufferCap.TryReadFrom(bus.Send(dispCap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(128, 96, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var fbCap));
        Assert.True(BufferCap.TryReadFrom(bus.Send(dispCap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(64, 64, PixelFormat.Rgba8888Srgb).Encode()).PayloadBytes.Span, out var cmdCap));

        // Build H3DC v1 command buffer exercising every opcode!
        var builder = new H3dcCommandBufferBuilder(128, 96, clearRgba: 0xFF102030u);
        builder.AddClear(0xFF102030u);
        builder.AddDrawDropShadowQuad(12, 12, 48, 36, cornerRadius: 6f, shadowRadius: 6f, offsetX: 2f, offsetY: 3f, shadowRgba: 0x80000000u);
        builder.AddDrawRoundedRectQuad(12, 12, 48, 36, cornerRadius: 6f, rgba: 0xFFDDAA44u);
        builder.AddDrawRoundedRectQuad(12, 12, 48, 36, cornerRadius: 6f, rgba: 0xFFFFFFFFu, strokeThickness: 2f);

        // Inline 4x4 SDF glyph bitmap (solid center)
        var glyphSdf = new byte[16];
        Array.Fill(glyphSdf, (byte)255);
        builder.AddDrawSdfGlyph(20, 20, 12, 12, 0xFF00FF00u, 4, 4, glyphSdf);

        // Inline 2x2 RGBA curved quad texture
        var quadTex = new byte[16];
        for (var i = 0; i < 4; i++)
        {
            quadTex[i * 4] = 0xEE;
            quadTex[(i * 4) + 1] = 0x33;
            quadTex[(i * 4) + 2] = 0x99;
            quadTex[(i * 4) + 3] = 0xFF;
        }

        builder.AddBlitCurvedQuad(70, 16, 40, 56, 0xFFFFFFFFu, curvature: 0.1f, srcWidth: 2, srcHeight: 2, srcRgbaPixels: quadTex);

        // Clip rect + FillRect that should stay strictly inside clip
        builder.AddSetClipRect(4, 70, 20, 16);
        builder.AddFillRect(0, 60, 60, 40, 0xFF0000FFu);

        var cmdBytes = builder.Build();
        Assert.True(bus.Buffers.TryWriteComputeBytes(cmdCap, 0, cmdBytes, out _));

        DisplayFrameEventArgs? frameArgs = null;
        display.FramePresented += (_, e) => frameArgs = e;

        var submitReq = new SubmitCommandListRequest(cmdCap, fbCap, (uint)cmdBytes.Length, H3dcEdgeRasterizer.SchemaVersion, SubmitCommandListRequest.PresentImmediateFlag);
        var submitResp = bus.Send(dispCap, DisplayCommandIds.SubmitCommandList, payload: submitReq.Encode());
        Assert.True(submitResp.Succeeded);
        Assert.Equal((ulong)builder.CommandCount, submitResp.ScalarResult);
        Assert.NotNull(frameArgs);
        Assert.Equal(128U, frameArgs!.Width);

        // Both buffers returned cleanly to ComputeOwned!
        Assert.True(bus.Buffers.TryGetComputeSpan(fbCap, requireWrite: false, out var fbSpan, out _));
        Assert.True(bus.Buffers.TryGetComputeSpan(cmdCap, requireWrite: true, out var cmdSpan, out _));

        // Verify background clear pixel at (1, 1)
        var bgOff = (1 * (int)stride) + (1 * 4);
        Assert.Equal((byte)0x30, fbSpan[bgOff]);
        Assert.Equal((byte)0x20, fbSpan[bgOff + 1]);
        Assert.Equal((byte)0x10, fbSpan[bgOff + 2]);

        // Verify clipped FillRect wrote blue inside (10, 75) and did NOT overwrite (2, 75) outside clip!
        var insideClip = (75 * (int)stride) + (10 * 4);
        Assert.Equal((byte)0xFF, fbSpan[insideClip]);
        Assert.Equal((byte)0x00, fbSpan[insideClip + 1]);
        Assert.Equal((byte)0x00, fbSpan[insideClip + 2]);
        var outsideClip = (75 * (int)stride) + (2 * 4);
        Assert.Equal((byte)0x30, fbSpan[outsideClip]);

        // Verify glyph center at (26, 26) is green
        var glyphOff = (26 * (int)stride) + (26 * 4);
        Assert.Equal((byte)0x00, fbSpan[glyphOff]);
        Assert.Equal((byte)0xFF, fbSpan[glyphOff + 1]);

        // Verify curved quad center at (90, 44) matches inline texture color (0xEE, 0x33, 0x99)
        var quadOff = (44 * (int)stride) + (90 * 4);
        Assert.Equal((byte)0xEE, fbSpan[quadOff]);
        Assert.Equal((byte)0x33, fbSpan[quadOff + 1]);
        Assert.Equal((byte)0x99, fbSpan[quadOff + 2]);

        // Deterministic front-buffer SHA-256 parity
        var hash1 = display.ComputeFrontBufferSha256();
        Assert.True(bus.Send(dispCap, DisplayCommandIds.SubmitCommandList, payload: submitReq.Encode()).Succeeded);
        Assert.Equal(hash1, display.ComputeFrontBufferSha256());

        // Negative controls: bad magic, bad version, unknown opcode, same buffer -> fail closed AND return buffers!
        cmdSpan[0] = (byte)'X';
        var badMagic = bus.Send(dispCap, DisplayCommandIds.SubmitCommandList, payload: submitReq.Encode());
        Assert.False(badMagic.Succeeded);
        Assert.Equal(HardwareErrorCodes.ContractViolation, badMagic.ErrorCode);
        Assert.True(bus.Buffers.TryGetComputeSpan(cmdCap, true, out _, out _)); // returned cleanly!
        Assert.True(bus.Buffers.TryGetComputeSpan(fbCap, true, out _, out _));

        // Restore magic, corrupt opcode 0 to unknown 0x99
        cmdBytes.AsSpan().CopyTo(cmdSpan);
        BinaryPrimitives.WriteUInt16LittleEndian(cmdSpan.Slice(H3dcEdgeRasterizer.HeaderByteSize, 2), 0x99);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(dispCap, DisplayCommandIds.SubmitCommandList, payload: submitReq.Encode()).ErrorCode);

        // Wrong schema version
        var badVerReq = submitReq with { CommandSchemaVersion = 99 };
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(dispCap, DisplayCommandIds.SubmitCommandList, payload: badVerReq.Encode()).ErrorCode);

        // Same buffer for cmd & target fb -> BufferFault
        var sameBufReq = submitReq with { TargetFramebuffer = cmdCap };
        Assert.Equal(HardwareErrorCodes.BufferFault, bus.Send(dispCap, DisplayCommandIds.SubmitCommandList, payload: sameBufReq.Encode()).ErrorCode);
    }

    [Fact]
    public void BufferCap_ForgedPermissionBitsOnWireStruct_RejectedByAllEdgeActors()
    {
        // Regression for Audit Finding #4: flipping permission bits on a BufferCap wire struct
        // must fail closed against authoritative BufferCapTable entry.Permissions across all edge actors.
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);

        using var disk = new DiskEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, blockCount: 8);
        var diskDesc = bus.AttachPeripheral(disk);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, diskDesc.DeviceId).PayloadBytes.Span, out var diskCap));

        var entropy = new EntropyEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, deterministicSeed: 7);
        var entDesc = bus.AttachPeripheral(entropy);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, entDesc.DeviceId).PayloadBytes.Span, out var entCap));

        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers);
        var cryDesc = bus.AttachPeripheral(crypto);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryDesc.DeviceId).PayloadBytes.Span, out var cryCap));

        var display = new DisplayEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            clock,
            features: DisplayFeatures.CommandList | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize);
        var dispDesc = bus.AttachPeripheral(display);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dispDesc.DeviceId).PayloadBytes.Span, out var dispCap));
        Assert.True(bus.Send(dispCap, DisplayCommandIds.SetMode, payload: new SetModeRequest(64, 64, 60_000, PixelFormat.Rgba8888Srgb).Encode()).Succeeded);

        // Allocate strictly Read-only buffers and forge Write onto the wire struct!
        Assert.True(bus.Buffers.TryAllocate(disk.ActorId, DiskEdgeActor.BlockSize, CapPermissions.Read, 0, out var diskRo, out _));
        var diskForgedRw = diskRo with { Permissions = CapPermissions.Read | CapPermissions.Write };
        Assert.Equal(HardwareErrorCodes.PermissionDenied, bus.Send(diskCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(diskForgedRw, 0, 1).Encode()).ErrorCode);

        Assert.True(bus.Buffers.TryAllocate(entropy.ActorId, 256, CapPermissions.Read, 0, out var entRo, out _));
        var entForgedRw = entRo with { Permissions = CapPermissions.Read | CapPermissions.Write };
        Assert.Equal(HardwareErrorCodes.PermissionDenied, bus.Send(entCap, EntropyCommandIds.GetRandomBytes, payload: new EntropyDmaRequest(entForgedRw, 0, 32).Encode()).ErrorCode);

        Assert.True(bus.Buffers.TryAllocate(crypto.ActorId, 256, CapPermissions.Read, 0, out var cryRoIn, out _));
        Assert.True(bus.Buffers.TryAllocate(crypto.ActorId, 256, CapPermissions.Read, 0, out var cryRoOut, out _));
        var cryForgedOut = cryRoOut with { Permissions = CapPermissions.Read | CapPermissions.Write };
        var shaEnv = new CryptoDmaEnvelope(cryRoIn, 0, 16, cryForgedOut, 0, 64).Encode();
        Assert.Equal(HardwareErrorCodes.PermissionDenied, bus.Send(cryCap, CryptoCommandIds.Sha256, CryptoDispatchMode.DmaBuffers, shaEnv).ErrorCode);

        // Also test Write-only input forged with Read rejected by CryptoEdgeActor & DiskEdgeActor.WriteBlocks
        Assert.True(bus.Buffers.TryAllocate(disk.ActorId, DiskEdgeActor.BlockSize, CapPermissions.Write, 0, out var diskWo, out _));
        var diskForgedRead = diskWo with { Permissions = CapPermissions.Read | CapPermissions.Write };
        Assert.Equal(HardwareErrorCodes.PermissionDenied, bus.Send(diskCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(diskForgedRead, 0, 1).Encode()).ErrorCode);

        Assert.True(bus.Buffers.TryAllocate(display.ActorId, 4096, CapPermissions.Read | CapPermissions.Write, 0, out var dispCmd, out _));
        Assert.True(bus.Buffers.TryAllocate(display.ActorId, 64 * 64 * 4, CapPermissions.Read, 0, out var dispFbRo, out _));
        var builder = new H3dcCommandBufferBuilder(64, 64, 0xFF000000u);
        builder.AddClear(0xFF112233u);
        var cmdBytes = builder.Build();
        Assert.True(bus.Buffers.TryWriteComputeBytes(dispCmd, 0, cmdBytes, out _));
        var dispForgedFb = dispFbRo with { Permissions = CapPermissions.Read | CapPermissions.Write };
        var submitReq = new SubmitCommandListRequest(dispCmd, dispForgedFb, (uint)cmdBytes.Length, H3dcEdgeRasterizer.SchemaVersion).Encode();
        Assert.Equal(HardwareErrorCodes.PermissionDenied, bus.Send(dispCap, DisplayCommandIds.SubmitCommandList, payload: submitReq).ErrorCode);
    }

    [Fact]
    public void DmaReplay_EntropyCryptoAndDisk_PopulateBufferCapsBitIdenticallyWithoutLiveHardware()
    {
        // Regression for Audit Finding #5: DMA replay populates BufferCap memory bit-identically
        // from ReplayLog without executing live CSPRNG, live keygen, or live disk reads!
        byte[] recordedEntropy = new byte[64];
        byte[] recordedEdKeyPair = new byte[64];
        byte[] recordedDiskBlock = new byte[DiskEdgeActor.BlockSize];
        ReplayLog replayLog;

        // 1. Record live session using non-deterministic OS CSPRNG + live SecureRandom + populated disk.
        {
            var bus1 = new PeripheralBus(new ActorDirectory(), new ClockEdgeActor());
            using var disk1 = new DiskEdgeActor(bus1.Directory.AllocatePeripheralActorId(), bus1.Buffers, blockCount: 8, edgeTileId: 0);
            var entropy1 = new EntropyEdgeActor(bus1.Directory.AllocatePeripheralActorId(), bus1.Buffers, edgeTileId: 0);
            var crypto1 = new CryptoEdgeActor(bus1.Directory.AllocatePeripheralActorId(), bus1.Buffers, edgeTileId: 0);

            var dDesc = bus1.AttachPeripheral(disk1);
            var eDesc = bus1.AttachPeripheral(entropy1);
            var cDesc = bus1.AttachPeripheral(crypto1);

            Assert.True(CapabilityToken.TryReadFrom(bus1.Send(bus1.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dDesc.DeviceId).PayloadBytes.Span, out var dCap));
            Assert.True(CapabilityToken.TryReadFrom(bus1.Send(bus1.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, eDesc.DeviceId).PayloadBytes.Span, out var eCap));
            Assert.True(CapabilityToken.TryReadFrom(bus1.Send(bus1.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cDesc.DeviceId).PayloadBytes.Span, out var cCap));

            Assert.True(BufferCap.TryReadFrom(bus1.Send(eCap, EntropyCommandIds.AllocBuffer, argument: 128).PayloadBytes.Span, out var eBuf));
            Assert.True(bus1.Send(eCap, EntropyCommandIds.GetRandomBytes, payload: new EntropyDmaRequest(eBuf, 0, 64).Encode()).Succeeded);
            Assert.True(bus1.Buffers.TryReadComputeBytes(eBuf, 0, recordedEntropy, out _));

            Assert.True(BufferCap.TryReadFrom(bus1.Send(cCap, CryptoCommandIds.AllocBuffer, argument: 256).PayloadBytes.Span, out var cBuf));
            var keygenEnv = new CryptoDmaEnvelope(cBuf, 0, 0, cBuf, 64, 64).Encode();
            Assert.True(bus1.Send(cCap, CryptoCommandIds.Ed25519Keygen, CryptoDispatchMode.DmaBuffers, keygenEnv).Succeeded);
            Assert.True(bus1.Buffers.TryReadComputeBytes(cBuf, 64, recordedEdKeyPair, out _));

            Assert.True(BufferCap.TryReadFrom(bus1.Send(dCap, DiskCommandIds.AllocBuffer, argument: DiskEdgeActor.BlockSize).PayloadBytes.Span, out var dBuf));
            var pattern = new byte[DiskEdgeActor.BlockSize];
            for (var i = 0; i < pattern.Length; i++)
            {
                pattern[i] = (byte)((i * 29) ^ 0x5A);
            }

            Assert.True(bus1.Buffers.TryWriteComputeBytes(dBuf, 0, pattern, out _));
            Assert.True(bus1.Send(dCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(dBuf, StartBlock: 3, BlockCount: 1).Encode()).Succeeded);
            Assert.True(bus1.Buffers.TryWriteComputeBytes(dBuf, 0, new byte[DiskEdgeActor.BlockSize], out _));
            Assert.True(bus1.Send(dCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(dBuf, StartBlock: 3, BlockCount: 1).Encode()).Succeeded);
            Assert.True(bus1.Buffers.TryReadComputeBytes(dBuf, 0, recordedDiskBlock, out _));
            Assert.Equal(pattern, recordedDiskBlock);

            replayLog = bus1.ExportReplayLog();
        }

        // 2. Replay on a fresh bus with live OS CSPRNG + fresh SecureRandom + ALL-ZERO disk image!
        {
            var bus2 = new PeripheralBus(new ActorDirectory(), new ClockEdgeActor(), replayInput: replayLog);
            using var disk2 = new DiskEdgeActor(bus2.Directory.AllocatePeripheralActorId(), bus2.Buffers, blockCount: 8, edgeTileId: 0);
            var entropy2 = new EntropyEdgeActor(bus2.Directory.AllocatePeripheralActorId(), bus2.Buffers, edgeTileId: 0);
            var crypto2 = new CryptoEdgeActor(bus2.Directory.AllocatePeripheralActorId(), bus2.Buffers, edgeTileId: 0);

            var dDesc = bus2.AttachPeripheral(disk2);
            var eDesc = bus2.AttachPeripheral(entropy2);
            var cDesc = bus2.AttachPeripheral(crypto2);

            Assert.True(CapabilityToken.TryReadFrom(bus2.Send(bus2.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dDesc.DeviceId).PayloadBytes.Span, out var dCap));
            Assert.True(CapabilityToken.TryReadFrom(bus2.Send(bus2.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, eDesc.DeviceId).PayloadBytes.Span, out var eCap));
            Assert.True(CapabilityToken.TryReadFrom(bus2.Send(bus2.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cDesc.DeviceId).PayloadBytes.Span, out var cCap));

            Assert.True(BufferCap.TryReadFrom(bus2.Send(eCap, EntropyCommandIds.AllocBuffer, argument: 128).PayloadBytes.Span, out var eBuf));
            Assert.True(bus2.Send(eCap, EntropyCommandIds.GetRandomBytes, payload: new EntropyDmaRequest(eBuf, 0, 64).Encode()).Succeeded);
            var replayedEntropy = new byte[64];
            Assert.True(bus2.Buffers.TryReadComputeBytes(eBuf, 0, replayedEntropy, out _));
            Assert.Equal(recordedEntropy, replayedEntropy);
            Assert.Equal(0UL, entropy2.TotalBytesGenerated); // Live CSPRNG was NEVER called during replay!

            Assert.True(BufferCap.TryReadFrom(bus2.Send(cCap, CryptoCommandIds.AllocBuffer, argument: 256).PayloadBytes.Span, out var cBuf));
            var keygenEnv = new CryptoDmaEnvelope(cBuf, 0, 0, cBuf, 64, 64).Encode();
            Assert.True(bus2.Send(cCap, CryptoCommandIds.Ed25519Keygen, CryptoDispatchMode.DmaBuffers, keygenEnv).Succeeded);
            var replayedEdKeyPair = new byte[64];
            Assert.True(bus2.Buffers.TryReadComputeBytes(cBuf, 64, replayedEdKeyPair, out _));
            Assert.Equal(recordedEdKeyPair, replayedEdKeyPair);
            Assert.Equal(0UL, crypto2.TotalOperations); // Live SecureRandom keygen was NEVER called during replay!

            Assert.True(BufferCap.TryReadFrom(bus2.Send(dCap, DiskCommandIds.AllocBuffer, argument: DiskEdgeActor.BlockSize).PayloadBytes.Span, out var dBuf));
            // WriteBlocks during replay does NOT write live disk2, yet ReadBlocks MUST still populate recordedDiskBlock from ReplayLog!
            Assert.True(bus2.Send(dCap, DiskCommandIds.WriteBlocks, payload: new DiskBlockIoRequest(dBuf, StartBlock: 3, BlockCount: 1).Encode()).Succeeded);
            Assert.True(bus2.Send(dCap, DiskCommandIds.ReadBlocks, payload: new DiskBlockIoRequest(dBuf, StartBlock: 3, BlockCount: 1).Encode()).Succeeded);
            var replayedDiskBlock = new byte[DiskEdgeActor.BlockSize];
            Assert.True(bus2.Buffers.TryReadComputeBytes(dBuf, 0, replayedDiskBlock, out _));
            Assert.Equal(recordedDiskBlock, replayedDiskBlock);
            Assert.Equal(0UL, disk2.TotalBlocksRead); // Live disk was NEVER read during replay!
        }
    }

    [Fact]
    public void H3dcEdgeRasterizer_ExtremeFloatOffsetsAndIntMaxCoordinates_FailClosedAndClampDeterministically()
    {
        // Regression for Audit Finding #9: ARM64-safe float range validation before casts + long coord clamping.
        var fb = new byte[64 * 64 * 4];

        // 1. Extreme float payload offset (1e30f) in DrawSdfGlyph -> must fail closed with ContractViolation!
        var badSdf = new byte[H3dcEdgeRasterizer.HeaderByteSize + H3dcEdgeRasterizer.CommandByteSize + 16];
        H3dcEdgeRasterizer.MagicBytes.CopyTo(badSdf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(badSdf.AsSpan(4, 4), H3dcEdgeRasterizer.SchemaVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(badSdf.AsSpan(8, 4), 64);
        BinaryPrimitives.WriteUInt32LittleEndian(badSdf.AsSpan(12, 4), 64);
        BinaryPrimitives.WriteUInt32LittleEndian(badSdf.AsSpan(20, 4), 1);
        var rec = badSdf.AsSpan(H3dcEdgeRasterizer.HeaderByteSize, H3dcEdgeRasterizer.CommandByteSize);
        BinaryPrimitives.WriteUInt16LittleEndian(rec[0..2], (ushort)H3dcEdgeOpcode.DrawSdfGlyph);
        BinaryPrimitives.WriteSingleLittleEndian(rec[24..28], 1e30f); // f0 = huge payload offset
        BinaryPrimitives.WriteSingleLittleEndian(rec[28..32], 4f);
        BinaryPrimitives.WriteSingleLittleEndian(rec[32..36], 4f);
        Assert.False(H3dcEdgeRasterizer.TryExecute(badSdf, fb, out _, out _, out _, out _, out var sdfErr));
        Assert.Equal(HardwareErrorCodes.ContractViolation, sdfErr);

        // 2. Extreme float payload offset (1e30f) in BlitCurvedQuad -> must fail closed with ContractViolation!
        BinaryPrimitives.WriteUInt16LittleEndian(rec[0..2], (ushort)H3dcEdgeOpcode.BlitCurvedQuad);
        BinaryPrimitives.WriteSingleLittleEndian(rec[24..28], 0.1f);
        BinaryPrimitives.WriteSingleLittleEndian(rec[28..32], 1e30f); // f1 = huge payload offset
        BinaryPrimitives.WriteSingleLittleEndian(rec[32..36], 4f);
        BinaryPrimitives.WriteSingleLittleEndian(rec[36..40], 4f);
        Assert.False(H3dcEdgeRasterizer.TryExecute(badSdf, fb, out _, out _, out _, out _, out var quadErr));
        Assert.Equal(HardwareErrorCodes.ContractViolation, quadErr);

        // 3. int.MaxValue coordinates & 1e20f shadowRadius/offsets -> must clamp cleanly without overflow or crash!
        var builder = new H3dcCommandBufferBuilder(64, 64, 0xFF000000u);
        builder.AddClear(0xFF102030u);
        builder.AddSetClipRect(0, 0, int.MaxValue, int.MaxValue);
        builder.AddFillRect(int.MaxValue - 2, int.MaxValue - 2, 100, 100, 0xFFFF0000u);
        builder.AddDrawRoundedRectQuad(int.MaxValue - 2, int.MaxValue - 2, 100, 100, cornerRadius: 4f, rgba: 0xFF00FF00u);
        builder.AddDrawDropShadowQuad(10, 10, 20, 20, cornerRadius: 4f, shadowRadius: 1e20f, offsetX: 1e20f, offsetY: 1e20f, shadowRgba: 0x80000000u);
        builder.AddDrawDropShadowQuad(10, 10, 20, 20, cornerRadius: 4f, shadowRadius: 1e20f, offsetX: 0f, offsetY: 0f, shadowRgba: 0x80000000u);
        builder.AddBlitCurvedQuad(int.MaxValue - 2, int.MaxValue - 2, 100, 100, 0xFFFFFFFFu, curvature: 0.25f);
        var cmdBuf = builder.Build();
        Assert.True(H3dcEdgeRasterizer.TryExecute(cmdBuf, fb, out _, out _, out _, out var executed, out _));
        Assert.Equal(7u, executed);
    }

    [Fact]
    public void H3dcEdgeRasterizer_BeginEndCurvedSurface_TrueCylindricalPerspective_CurvedShadow_And_MalformedSafety()
    {
        const int vpW = 640;
        const int vpH = 360;
        var stride = (int)DisplayMode.ComputeAlignedStride(vpW, PixelFormat.Rgba8888Srgb);
        var fb = new byte[stride * vpH];
        var focalPx = (vpW * 0.5f) / MathF.Tan(24f * (MathF.PI / 180f));
        var slotArcRad = 14f * (MathF.PI / 180f);
        var sideYawRad = 18f * (MathF.PI / 180f);

        // Background color: warm cream (236, 233, 226, 255) = 0xFFE2E9ECu LE.
        const uint bgRgba = 0xFFE2E9ECu;
        // Surface color: distinct bright blue (40, 120, 220, 255) = 0xFFDC7828u LE.
        const uint surfRgba = 0xFFDC7828u;
        const uint shadowRgba = 0x9014120Eu;

        // 1. Render a center window (yaw = 0) and a right-side window (yaw = +18 deg) with curved shadows!
        var builder = new H3dcCommandBufferBuilder(vpW, vpH, bgRgba);
        builder.AddClear(bgRgba);

        builder.AddBeginCurvedSurface(120, 160, surfRgba, cornerRadius: 8f);
        builder.AddFillRect(8, 24, 104, 128, 0xFFFDFCF9u); // crisp white content well
        builder.AddEndCurvedSurface(vpW, vpH, flags: 1, shadowRgba: shadowRgba, relYawRad: 0f, slotArcRad: slotArcRad, yCenterOffsetMeters: 0f, focalPx: focalPx);

        builder.AddBeginCurvedSurface(120, 160, surfRgba, cornerRadius: 8f);
        builder.AddFillRect(8, 24, 104, 128, 0xFFFDFCF9u);
        builder.AddEndCurvedSurface(vpW, vpH, flags: 1, shadowRgba: shadowRgba, relYawRad: sideYawRad, slotArcRad: slotArcRad, yCenterOffsetMeters: 0f, focalPx: focalPx);

        var cmdBytes = builder.Build();
        Assert.True(H3dcEdgeRasterizer.TryExecute(cmdBytes, fb, out var w, out var h, out _, out var executed, out var err));
        Assert.Equal(0, err);
        Assert.Equal((uint)vpW, w);
        Assert.Equal((uint)vpH, h);
        Assert.Equal(7u, executed);

        // Helper: measure vertical height of bright window interior (excluding dark shadow) at screen column px.
        int MeasureWindowColumnHeight(int px, out int topY, out int botY)
        {
            topY = -1;
            botY = -1;
            for (var py = 0; py < vpH; py++)
            {
                var off = (py * stride) + (px * 4);
                var r = fb[off];
                var g = fb[off + 1];
                var b = fb[off + 2];
                // Window pixels are either blue frame (b > 200, r < 100) or white well (r > 245, g > 245, b > 245).
                var isWindow = (b > 190 && r < 120) || (r > 245 && g > 245 && b > 245);
                if (isWindow)
                {
                    if (topY < 0)
                    {
                        topY = py;
                    }

                    botY = py;
                }
            }

            return topY >= 0 ? (botY - topY) + 1 : 0;
        }

        // Center column (px = 320) must hit the center window and have a darkened curved shadow right beneath botY!
        var centerH = MeasureWindowColumnHeight(vpW / 2, out var centerTop, out var centerBot);
        Assert.True(centerH > 120, $"Expected tall center window column, got {centerH}.");
        Assert.True(centerBot + 5 < vpH);
        var shadowOff = ((centerBot + 5) * stride) + ((vpW / 2) * 4);
        Assert.True(
            fb[shadowOff] < 230 && fb[shadowOff + 1] < 228 && fb[shadowOff + 2] < 220,
            $"Expected curved shadow below center window to darken background, got RGB=({fb[shadowOff]},{fb[shadowOff + 1]},{fb[shadowOff + 2]}).");

        // Side window at +18 deg (spanning +11 deg .. +25 deg):
        // Measure near inner edge (+13 deg) vs near outer edge (+23 deg): concave cylinder MUST make outer edge taller!
        var innerPx = (int)MathF.Round((vpW * 0.5f) + (MathF.Tan(13f * (MathF.PI / 180f)) * focalPx));
        var outerPx = (int)MathF.Round((vpW * 0.5f) + (MathF.Tan(23f * (MathF.PI / 180f)) * focalPx));
        var innerH = MeasureWindowColumnHeight(innerPx, out _, out _);
        var outerH = MeasureWindowColumnHeight(outerPx, out _, out _);
        Assert.True(innerH > 100 && outerH > 100, $"Expected side window hits at innerPx={innerPx} (h={innerH}) and outerPx={outerPx} (h={outerH}).");
        Assert.True(outerH > innerH, $"Concave 3D cylinder outer edge ({outerH}px) must be taller than inner edge ({innerH}px).");

        // 2. Malformed / unclosed / nested / out-of-range curved surface commands MUST no-op safely without crashing!
        var malformed = new H3dcCommandBufferBuilder(vpW, vpH, bgRgba);
        malformed.AddClear(bgRgba);
        malformed.AddEndCurvedSurface(vpW, vpH, 1, shadowRgba, 0f, slotArcRad, 0f, focalPx); // unmatched End
        malformed.AddBeginCurvedSurface(0, 100, surfRgba, 8f);                               // invalid W=0
        malformed.AddBeginCurvedSurface(600, 100, surfRgba, 8f);                             // invalid W>512
        malformed.AddBeginCurvedSurface(100, 700, surfRgba, 8f);                             // invalid H>640
        malformed.AddBeginCurvedSurface(120, 160, surfRgba, 8f);                             // valid Begin
        malformed.AddBeginCurvedSurface(80, 80, surfRgba, 4f);                               // nested Begin (no-op)
        malformed.AddEndCurvedSurface(vpW, vpH, 1, shadowRgba, 0f, 0.001f, 0f, focalPx);     // invalid tiny arc
        malformed.AddBeginCurvedSurface(120, 160, surfRgba, 8f);                             // unclosed Begin at end!
        malformed.AddFillRect(0, 0, 10, 10, 0xFF00FF00u);

        Assert.True(H3dcEdgeRasterizer.TryExecute(malformed.Build(), fb, out _, out _, out _, out _, out _));

        // 3. Subsequent normal execution works cleanly with zero leaked curved-surface state!
        var recovery = new H3dcCommandBufferBuilder(vpW, vpH, bgRgba);
        recovery.AddClear(0xFF112233u);
        Assert.True(H3dcEdgeRasterizer.TryExecute(recovery.Build(), fb, out _, out _, out _, out _, out _));
        Assert.Equal((byte)0x33, fb[0]);
        Assert.Equal((byte)0x22, fb[1]);
        Assert.Equal((byte)0x11, fb[2]);
    }

    [Fact]
    public void CryptoEdgeActor_HardeningAndWireCodecExactLengths_Enforced()
    {
        // Regression for Audit Findings #11 and #14.
        Assert.Throws<ArgumentException>(() => CryptoWireCodec.EncodeChaChaSeal(new byte[31], new byte[12], [], []));
        Assert.Throws<ArgumentException>(() => CryptoWireCodec.EncodeChaChaSeal(new byte[32], new byte[11], [], []));
        Assert.Throws<ArgumentException>(() => CryptoWireCodec.EncodeChaChaOpen(new byte[31], new byte[12], [], [], new byte[16]));
        Assert.Throws<ArgumentException>(() => CryptoWireCodec.EncodeChaChaOpen(new byte[32], new byte[12], [], [], new byte[15]));

        // Length overflow in DecodeLengthPrefixedKeyPair (pubLen = uint.MaxValue, privLen = 1 -> 32-bit wrap would equal 8!).
        var overflowKeyPair = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(overflowKeyPair.AsSpan(0, 4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(overflowKeyPair.AsSpan(4, 4), 1);
        Assert.Throws<ArgumentException>(() => CryptoWireCodec.DecodeLengthPrefixedKeyPair(overflowKeyPair));

        var bus = new PeripheralBus(new ActorDirectory(), new ClockEdgeActor());
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers);
        var desc = bus.AttachPeripheral(crypto);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc.DeviceId).PayloadBytes.Span, out var cap));

        // Default Argon2id caps: <= 262_144 KiB memory, <= 16 iterations.
        var salt = new byte[16];
        var pass = "pass"u8;
        var tooMuchMem = CryptoWireCodec.EncodeArgon2idDerive(262_145, 1, 1, 32, salt, pass);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, CryptoCommandIds.Argon2idDerive, CryptoDispatchMode.Inline, tooMuchMem).ErrorCode);
        var tooManyIter = CryptoWireCodec.EncodeArgon2idDerive(64, 17, 1, 32, salt, pass);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, CryptoCommandIds.Argon2idDerive, CryptoDispatchMode.Inline, tooManyIter).ErrorCode);

        // Corrupt ML-KEM-768 decap private key & corrupt ML-DSA-65 signing key fail closed cleanly without uncaught exceptions.
        var badKemDecap = CryptoWireCodec.EncodeMlKem768Decap(new byte[16], new byte[CryptoWireCodec.MlKem768CiphertextLength]);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, CryptoCommandIds.MlKem768Decap, CryptoDispatchMode.Inline, badKemDecap).ErrorCode);
        var badDsaSign = CryptoWireCodec.EncodeMlDsa65Sign(new byte[16], "msg"u8);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, CryptoCommandIds.MlDsa65Sign, CryptoDispatchMode.Inline, badDsaSign).ErrorCode);
    }

    [Fact]
    public void PeripheralBus_DeliverPushedEvent_BackpressureDoesNotConsumeCredits()
    {
        // Regression for Audit Finding #13: when ChipSimulator.EnqueueExternalSendMessage returns false,
        // DeliverPushedEvent returns QueueFull and CreditSubscriptionStream restores the credit instead of consuming it.
        var tpl = new NetTemplate(
            "idle_sink",
            ContentHash.Zero,
            1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(0)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);
        tpl = tpl with { ContentHash = LbcCodec.ComputeTemplateHash(tpl) };
        var container = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [tpl], [], 0);
        var sim = new ChipSimulator(container, new SimulatorConfig(MeshWidth: 2, MeshHeight: 1))
        {
            MaxExternalPushQueueDepth = 1,
        };
        var bus = new PeripheralBus(sim);
        var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Clock);
        var kDesc = bus.AttachPeripheral(kbd);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, kDesc.DeviceId).PayloadBytes.Span, out var kCap));

        var sinkCap = bus.RegisterSink(91_001);
        Assert.True(bus.Send(kCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, credits: 2), sinkCap.ToBytes()).Succeeded);

        // First push fills MaxExternalPushQueueDepth (1): succeeds and consumes 1 credit (2 -> 1).
        kbd.InjectKeyEvent(hidUsage: 0x04, action: KeyAction.Down, modifiers: KeyModifiers.None, utf8Codepoint: 'a');
        Assert.Single(bus.DrainSinkEvents(91_001));

        // Second push hits backpressure (EnqueueExternalSendMessage == false): must NOT consume credit and stays buffered!
        kbd.InjectKeyEvent(hidUsage: 0x05, action: KeyAction.Down, modifiers: KeyModifiers.None, utf8Codepoint: 'b');
        Assert.Empty(bus.DrainSinkEvents(91_001));

        // Lift backpressure and grant 1 credit (triggers flush of buffered 2nd key):
        // Preserved credit (1) + newly granted (1) - flushed 2nd key (1) == 1 remaining credit (would be 0 if leaked!).
        sim.MaxExternalPushQueueDepth = 4;
        var grantResp = bus.Send(kCap, PeripheralCommandIds.GrantCredits, argument: 1);
        Assert.True(grantResp.Succeeded);
        Assert.Equal(1UL, grantResp.ScalarResult);
        Assert.Single(bus.DrainSinkEvents(91_001));
    }

    [Fact]
    public void H3dcEdgeRasterizer_BilinearSdfGlyph_SubPixelGradient_EdgeClamping_Determinism_And_ZeroAllocs()
    {
        // 1. Construct a 4x4 two-valued diagonal SDF (0 outside, 255 inside) upscaled to 64x64
        //    AND an 8x8 smooth analytical diagonal SDF upscaled to 48x48.
        //    Under nearest-neighbor, a binary 4x4 SDF can ONLY produce 0 or 255 (strictly ZERO intermediate values!).
        //    Under true bilinear SDF interpolation with half-texel alignment, intermediate anti-aliased edge values
        //    strictly between 1 and 254 emerge along the diagonal!
        byte[] binaryDiagSdf =
        [
            0,   0,   0, 255,
            0,   0, 255, 255,
            0, 255, 255, 255,
            255, 255, 255, 255,
        ];

        var smoothDiagSdf = new byte[8 * 8];
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var signedDist = (x + y - 7.0) / Math.Sqrt(2.0);
                var norm = Math.Clamp(0.5 + (signedDist / 6.0), 0.0, 1.0);
                smoothDiagSdf[(y * 8) + x] = (byte)Math.Clamp((int)Math.Round(norm * 255.0), 0, 255);
            }
        }

        const uint vpW = 128;
        const uint vpH = 96;
        var stride = (int)DisplayMode.ComputeAlignedStride(vpW, PixelFormat.Rgba8888Srgb);
        var fbA = new byte[stride * vpH];
        var fbB = new byte[stride * vpH];

        var b = new H3dcCommandBufferBuilder(vpW, vpH, clearRgba: 0xFF000000u);
        b.AddClear(0xFF000000u);
        b.AddDrawSdfGlyph(4, 16, 60, 60, 0xFFFFFFFFu, 4, 4, binaryDiagSdf, edgeThreshold: 0.5f);
        b.AddDrawSdfGlyph(72, 16, 48, 48, 0xFFFFFFFFu, 8, 8, smoothDiagSdf, edgeThreshold: 0.5f);
        var cmdBytes = b.Build();

        Assert.True(H3dcEdgeRasterizer.TryExecute(cmdBytes, fbA, out _, out _, out _, out var execA, out var errA));
        Assert.Equal(3u, execA);
        Assert.Equal((ushort)0, errA);

        var binaryIntermediate = new HashSet<byte>();
        var sawBlack = false;
        var sawWhite = false;
        for (var py = 16; py < 76; py++)
        {
            for (var px = 4; px < 64; px++)
            {
                var r = fbA[(py * stride) + (px * 4)];
                if (r == 0)
                {
                    sawBlack = true;
                }
                else if (r == 255)
                {
                    sawWhite = true;
                }
                else
                {
                    binaryIntermediate.Add(r);
                }
            }
        }

        Assert.True(sawBlack, "Expected pure outside pixels (0) in upscaled binary diagonal SDF.");
        Assert.True(sawWhite, "Expected pure inside pixels (255) in upscaled binary diagonal SDF.");
        Assert.True(
            binaryIntermediate.Count >= 3,
            $"Expected bilinear sub-pixel anti-aliasing on binary SDF (>= 3 distinct intermediate levels, impossible under nearest-neighbor), got {binaryIntermediate.Count}.");

        var smoothIntermediate = new HashSet<byte>();
        for (var py = 16; py < 64; py++)
        {
            for (var px = 72; px < 120; px++)
            {
                var r = fbA[(py * stride) + (px * 4)];
                if (r is > 0 and < 255)
                {
                    smoothIntermediate.Add(r);
                }
            }
        }

        Assert.True(
            smoothIntermediate.Count >= 10,
            $"Expected rich bilinear sub-pixel anti-aliasing on smooth 8x8 SDF (>= 10 distinct intermediate levels), got {smoothIntermediate.Count}.");

        // 2. Determinism & zero steady-state heap allocations!
        Assert.True(H3dcEdgeRasterizer.TryExecute(cmdBytes, fbB, out _, out _, out _, out _, out _));
        Assert.Equal(fbA, fbB);

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var iter = 0; iter < 16; iter++)
        {
            Assert.True(H3dcEdgeRasterizer.TryExecute(cmdBytes, fbB, out _, out _, out _, out _, out _));
        }

        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);

        // 3. Negative controls & boundary clamping:
        //    zero/negative dst size, completely clipped-out glyph, 1x1 SDF, and extreme edge thresholds (0.0f / 1.0f / -10f / +10f).
        byte[] singleZero = [0];
        byte[] singleFull = [255];
        var edgeCases = new H3dcCommandBufferBuilder(vpW, vpH, clearRgba: 0xFF000000u);
        edgeCases.AddClear(0xFF000000u);
        edgeCases.AddDrawSdfGlyph(4, 4, 0, 16, 0xFFFFFFFFu, 4, 4, binaryDiagSdf);
        edgeCases.AddDrawSdfGlyph(4, 4, 16, 0, 0xFFFFFFFFu, 4, 4, binaryDiagSdf);
        edgeCases.AddDrawSdfGlyph(4, 4, -8, 16, 0xFFFFFFFFu, 4, 4, binaryDiagSdf);
        edgeCases.AddDrawSdfGlyph(-40, -40, 16, 16, 0xFFFFFFFFu, 4, 4, binaryDiagSdf);
        edgeCases.AddDrawSdfGlyph(200, 200, 16, 16, 0xFFFFFFFFu, 4, 4, binaryDiagSdf);
        // Zero SDF with minimum clamped threshold (0.0f -> 0.05f): MUST stay completely transparent (0)!
        edgeCases.AddDrawSdfGlyph(8, 8, 8, 8, 0xFFFFFFFFu, 1, 1, singleZero, edgeThreshold: 0.0f);
        // Full 255 SDF with maximum clamped threshold (10.0f -> 0.95f): MUST render solid white (255)!
        edgeCases.AddDrawSdfGlyph(24, 8, 8, 8, 0xFFFFFFFFu, 1, 1, singleFull, edgeThreshold: 10.0f);
        Assert.True(H3dcEdgeRasterizer.TryExecute(edgeCases.Build(), fbA, out _, out _, out _, out _, out _));
        Assert.Equal((byte)0, fbA[(12 * stride) + (12 * 4)]);
        Assert.Equal((byte)255, fbA[(12 * stride) + (28 * 4)]);

        // 3b. Fail-closed non-finite edgeThreshold (NaN, +Infinity, -Infinity): MUST reject with ContractViolation and ZERO framebuffer mutation!
        var fbSnapshot = (byte[])fbA.Clone();
        foreach (var badThreshold in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            var bad = new H3dcCommandBufferBuilder(vpW, vpH, clearRgba: 0xFF112233u);
            bad.AddClear(0xFF112233u);
            bad.AddDrawSdfGlyph(8, 8, 8, 8, 0xFFFFFFFFu, 1, 1, singleFull, edgeThreshold: badThreshold);
            Assert.False(H3dcEdgeRasterizer.TryExecute(bad.Build(), fbA, out _, out _, out _, out var badExec, out var badErr));
            Assert.Equal(0u, badExec);
            Assert.Equal(HardwareErrorCodes.ContractViolation, badErr);
            Assert.Equal(fbSnapshot, fbA);
        }

        // 4. Curved-surface bilinear SDF glyph rendering inside BeginCurvedSurface / EndCurvedSurface!
        var curved = new H3dcCommandBufferBuilder(128, 128, clearRgba: 0xFF000000u);
        curved.AddClear(0xFF000000u);
        curved.AddBeginCurvedSurface(64, 64, 0xFF000000u, cornerRadius: 4f);
        curved.AddDrawSdfGlyph(8, 8, 48, 48, 0xFFFFFFFFu, 8, 8, smoothDiagSdf, edgeThreshold: 0.5f);
        curved.AddEndCurvedSurface(128, 128, flags: 0, shadowRgba: 0u, relYawRad: 0f, slotArcRad: 0.25f, yCenterOffsetMeters: 0f, focalPx: 300f);
        var curvedStride = (int)DisplayMode.ComputeAlignedStride(128, PixelFormat.Rgba8888Srgb);
        var curvedFb = new byte[curvedStride * 128];
        Assert.True(H3dcEdgeRasterizer.TryExecute(curved.Build(), curvedFb, out _, out _, out _, out _, out _));

        var curvedIntermediate = 0;
        for (var i = 0; i < curvedFb.Length; i += 4)
        {
            if (curvedFb[i] is > 0 and < 255)
            {
                curvedIntermediate++;
            }
        }

        Assert.True(curvedIntermediate >= 10, $"Expected anti-aliased intermediate pixels on curved-surface SDF glyph, got {curvedIntermediate}.");
    }
}
