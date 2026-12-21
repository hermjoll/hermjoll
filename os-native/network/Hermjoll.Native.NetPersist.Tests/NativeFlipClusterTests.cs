using System.Buffers.Binary;
using Hermjoll.Native.Network;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;
using Xunit;

namespace Hermjoll.Native.NetPersist.Tests;

/// <summary>
/// Zero-mock live multi-instance native on-chip FLIP cluster tests!
/// Runs pure native Verdandi (<c>net/flip_codec</c>, <c>net/flip_router</c>, <c>persist/hjob_store</c>)
/// directly on TWO independent <c>8x8</c> BSP <see cref="ChipSimulator"/> instances linked over a real
/// <see cref="VirtualSwitchBackend"/> + <see cref="NicEdgeActor"/> + <see cref="CryptoEdgeActor"/> +
/// <see cref="EntropyEdgeActor"/> + <see cref="DiskEdgeActor"/>!
/// </summary>
public sealed class NativeFlipClusterTests
{
    private static SecureRandom CreateDeterministicRng(long seed)
    {
        var gen = new DigestRandomGenerator(new Sha256Digest());
        gen.AddSeedMaterial(seed);
        return new SecureRandom(gen);
    }

    private sealed class NativeFlipMachine : IDisposable
    {
        public NativeFlipMachine(
            LaeradrContainer container,
            ulong hwAddr,
            ulong nodeIdSeed,
            ulong bootCount,
            VirtualSwitchBackend switchBackend,
            long rngSeed)
        {
            Container = container;
            HwAddr = hwAddr;
            BootCount = bootCount;
            DeviceCapTag = NativeChipHarness.FindStructTagId(container, "DeviceCap__Release");
            BufferCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");

            var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
            Sim = new ChipSimulator(container, cfg);
            Bus = new PeripheralBus(Sim);

            Disk = new DiskEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Bus.Buffers, blockCount: 64);
            Crypto = new CryptoEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Bus.Buffers, secureRandom: CreateDeterministicRng(rngSeed));
            Entropy = new EntropyEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Bus.Buffers, deterministicSeed: (ulong)rngSeed);
            Nic = new NicEdgeActor(Bus.Directory.AllocatePeripheralActorId(), hwAddr, Bus.Buffers, Sim.ClockActor, switchBackend);

            var diskDesc = Bus.AttachPeripheral(Disk);
            var cryptoDesc = Bus.AttachPeripheral(Crypto);
            var entropyDesc = Bus.AttachPeripheral(Entropy);
            var nicDesc = Bus.AttachPeripheral(Nic);

            Assert.True(CapabilityToken.TryReadFrom(Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, diskDesc.DeviceId).PayloadBytes.Span, out var dCap));
            Assert.True(CapabilityToken.TryReadFrom(Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, cryptoDesc.DeviceId).PayloadBytes.Span, out var cCap));
            Assert.True(CapabilityToken.TryReadFrom(Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, entropyDesc.DeviceId).PayloadBytes.Span, out var eCap));
            Assert.True(CapabilityToken.TryReadFrom(Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, nicDesc.DeviceId).PayloadBytes.Span, out var nCap));
            DiskCap = dCap;
            CryptoCap = cCap;
            EntropyCap = eCap;
            NicCap = nCap;

            // Subscribe NIC RX sink and pre-post RX BufferCaps!
            SinkActorId = 70_000u + (uint)(hwAddr & 0xFFFFu);
            var sinkCap = Bus.RegisterSink(SinkActorId);
            Assert.True(Bus.Send(NicCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.RxFrames, 64), sinkCap.ToBytes()).Succeeded);

            Assert.True(BufferCap.TryReadFrom(Bus.Send(NicCap, NicCommandIds.AllocPacketBuffer, 4096).PayloadBytes.Span, out var txBuf));
            TxBuf = txBuf;
            for (var i = 0; i < 8; i++)
            {
                Assert.True(BufferCap.TryReadFrom(Bus.Send(NicCap, NicCommandIds.AllocPacketBuffer, 4096).PayloadBytes.Span, out var rxBuf));
                Assert.True(Bus.Send(NicCap, NicCommandIds.PostRxBuffer, payload: rxBuf.ToBytes()).Succeeded);
            }

            Assert.True(BufferCap.TryReadFrom(Bus.Send(CryptoCap, CryptoCommandIds.AllocBuffer, 8192).PayloadBytes.Span, out var cIn));
            Assert.True(BufferCap.TryReadFrom(Bus.Send(CryptoCap, CryptoCommandIds.AllocBuffer, 8192).PayloadBytes.Span, out var cOut));
            Assert.True(BufferCap.TryReadFrom(Bus.Send(DiskCap, DiskCommandIds.AllocBuffer, 4096).PayloadBytes.Span, out var ptBuf));
            CryptoInBuf = cIn;
            CryptoOutBuf = cOut;
            PlaintextBuf = ptBuf;

            // Generate hardware hybrid Ed25519 + ML-DSA-65 identity keypairs via live CryptoEdgeActor!
            var edResp = Bus.Send(CryptoCap, CryptoCommandIds.Ed25519Keygen, CryptoDispatchMode.Inline);
            Assert.True(edResp.Succeeded);
            Ed25519Pub = edResp.PayloadBytes.Span[..32].ToArray();
            Ed25519Priv = edResp.PayloadBytes.Span.Slice(32, 32).ToArray();

            var dsaResp = Bus.Send(CryptoCap, CryptoCommandIds.MlDsa65Keygen, CryptoDispatchMode.Inline);
            Assert.True(dsaResp.Succeeded);
            (MlDsa65Pub, MlDsa65Priv) = CryptoWireCodec.DecodeLengthPrefixedKeyPair(dsaResp.PayloadBytes.Span);

            // Derive self-certifying NodeId via CryptoEdgeActor SHA-256!
            var idPreimage = new byte[8 + Ed25519Pub.Length + MlDsa65Pub.Length];
            BinaryPrimitives.WriteUInt64LittleEndian(idPreimage.AsSpan(0, 8), nodeIdSeed);
            Ed25519Pub.CopyTo(idPreimage.AsSpan(8));
            MlDsa65Pub.CopyTo(idPreimage.AsSpan(8 + Ed25519Pub.Length));
            var nodeHashResp = Bus.Send(CryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.Inline, idPreimage);
            Assert.True(nodeHashResp.Succeeded);
            NodeId = nodeHashResp.PayloadBytes.ToArray();
        }

        public LaeradrContainer Container { get; }

        public ulong HwAddr { get; }

        public ulong BootCount { get; }

        public uint DeviceCapTag { get; }

        public uint BufferCapTag { get; }

        public ChipSimulator Sim { get; }

        public PeripheralBus Bus { get; }

        public DiskEdgeActor Disk { get; }

        public CryptoEdgeActor Crypto { get; }

        public EntropyEdgeActor Entropy { get; }

        public NicEdgeActor Nic { get; }

        public CapabilityToken DiskCap { get; }

        public CapabilityToken CryptoCap { get; }

        public CapabilityToken EntropyCap { get; }

        public CapabilityToken NicCap { get; }

        public uint SinkActorId { get; }

        public BufferCap TxBuf { get; }

        public BufferCap CryptoInBuf { get; }

        public BufferCap CryptoOutBuf { get; }

        public BufferCap PlaintextBuf { get; }

        public byte[] Ed25519Pub { get; }

        public byte[] Ed25519Priv { get; }

        public byte[] MlDsa65Pub { get; }

        public byte[] MlDsa65Priv { get; }

        public byte[] NodeId { get; }

        public void TransmitOnNic(ulong dstHwAddr, ushort protoTag, ushort length)
        {
            var req = new TransmitBufferRequest(TxBuf, new TxMeta(dstHwAddr, protoTag, 0, length));
            var resp = Bus.Send(NicCap, NicCommandIds.TransmitBuffer, payload: req.Encode());
            Assert.True(resp.Succeeded);
            var txRes = TxResult.Decode(resp.PayloadBytes.Span);
            Assert.Equal(TxStatus.Sent, txRes.Status);
        }

        public RxBufferFrameEvent DequeueRxFrame()
        {
            Assert.True(Bus.TryDequeueSinkEvent(SinkActorId, out var evt));
            Assert.Equal(NicEventTag.RxBufferFrame, evt.EventTag);
            return RxBufferFrameEvent.Decode(evt.Payload.Span);
        }

        public void RepostRxBuffer(BufferCap rxBuf)
        {
            Assert.True(Bus.Send(NicCap, NicCommandIds.PostRxBuffer, payload: rxBuf.ToBytes()).Succeeded);
        }

        public byte[] DeriveHybridPqSessionKey(ReadOnlySpan<byte> ssX25519, ReadOnlySpan<byte> ssMlKem, ulong transcriptTag)
        {
            var pre = new byte[ssX25519.Length + ssMlKem.Length + 8];
            ssX25519.CopyTo(pre);
            ssMlKem.CopyTo(pre.AsSpan(ssX25519.Length));
            BinaryPrimitives.WriteUInt64LittleEndian(pre.AsSpan(ssX25519.Length + ssMlKem.Length, 8), transcriptTag);
            var resp = Bus.Send(CryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.Inline, pre);
            Assert.True(resp.Succeeded);
            return resp.PayloadBytes.ToArray();
        }

        public (byte[] EdSig, byte[] DsaSig) SignHybridTranscript(ReadOnlySpan<byte> transcript)
        {
            var edSig = Bus.Send(CryptoCap, CryptoCommandIds.Ed25519Sign, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeEd25519Sign(Ed25519Priv, transcript));
            Assert.True(edSig.Succeeded);
            var dsaSig = Bus.Send(CryptoCap, CryptoCommandIds.MlDsa65Sign, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeMlDsa65Sign(MlDsa65Priv, transcript));
            Assert.True(dsaSig.Succeeded);
            return (edSig.PayloadBytes.ToArray(), dsaSig.PayloadBytes.ToArray());
        }

        public bool VerifyPeerHybridTranscript(ReadOnlySpan<byte> peerEdPub, ReadOnlySpan<byte> peerDsaPub, ReadOnlySpan<byte> edSig, ReadOnlySpan<byte> dsaSig, ReadOnlySpan<byte> transcript)
        {
            var edOk = Bus.Send(CryptoCap, CryptoCommandIds.Ed25519Verify, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeEd25519Verify(peerEdPub, edSig, transcript));
            var dsaOk = Bus.Send(CryptoCap, CryptoCommandIds.MlDsa65Verify, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeMlDsa65Verify(peerDsaPub, dsaSig, transcript));
            return edOk.Succeeded && edOk.ScalarResult == 1UL && dsaOk.Succeeded && dsaOk.ScalarResult == 1UL;
        }

        public void Dispose() => Disk.Dispose();
    }

    private static readonly Lazy<LaeradrContainer> ClusterContainer = new(() =>
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob
            import net/flip_codec as codec
            import net/flip_router as router

            func ProbeHardware
                nic_cap : io.DeviceCap
                crypto_cap : io.DeviceCap
                entropy_cap : io.DeviceCap
                clock_cap : io.DeviceCap
            yields (u64, u64, u64, u64)
                ret router.QueryNetworkHardwareSuite(
                    nic_cap = nic_cap,
                    crypto_cap = crypto_cap,
                    entropy_cap = entropy_cap,
                    clock_cap = clock_cap)
            end

            func EncodeHdp2OnChip
                tx_buf : mut io.BufferCap
                id_buf : mut io.BufferCap
                boot_count : u64
                udp_port : u16
                hw_addr : u64
            yields u32
                let nid = hjob.ReadHash256FromBuffer(buf = borrow! id_buf, offset = 0u32)
                let b = codec.Hdp2Beacon with
                    node_id = nid
                    boot_count = boot_count
                    udp_port = udp_port
                    capabilities = 0x0003u32
                    hw_addr = hw_addr
                end
                let len = codec.EncodeHdp2BeaconToBuffer(buf = borrow! tx_buf, offset = 0u32, beacon = b)
                let _ = tx_buf.Release()
                let _ = id_buf.Release()
                ret len
            end

            // Stages domain-separated "FLIP-KDF-V1\0I->R" or "R->I" input for CryptoEdgeActor.Sha256 directional key derivation!
            func StageDirectionalKdfOnChip
                kdf_in_buf : mut io.BufferCap
                master_buf : mut io.BufferCap
                is_i_to_r : bool
            yields (u16, u32)
                let master = hjob.ReadHash256FromBuffer(buf = borrow! master_buf, offset = 0u32)
                let (st, len) = codec.StageDirectionalKeyKdfInput(
                    kdf_in_buf = borrow! kdf_in_buf,
                    master_secret = master,
                    is_initiator_to_responder = is_i_to_r)
                let _ = kdf_in_buf.Release()
                let _ = master_buf.Release()
                ret (st, len)
            end

            // Decodes an HDP2 beacon from NIC RX BufferCap and runs native FlipPeerTable ingestion + reboot detection!
            func DecodeAndIngestHdp2WithRebootCheck
                rx_buf_1 : mut io.BufferCap
                rx_buf_2 : mut io.BufferCap
                tx_key_buf : mut io.BufferCap
                rx_key_buf : mut io.BufferCap
            yields (u16, u16, bool, u8, u64)
                let tbl = router.NewFlipPeerTable()
                let (d1, b1) = codec.DecodeHdp2BeaconFromBuffer(buf = borrow! rx_buf_1, offset = 0u32)
                let (i1, p1, reb1) = tbl.IngestHdp2Beacon(beacon = b1)
                let tx_k = hjob.ReadHash256FromBuffer(buf = borrow! tx_key_buf, offset = 0u32)
                let rx_k = hjob.ReadHash256FromBuffer(buf = borrow! rx_key_buf, offset = 0u32)
                let _ = tbl.AcceptClientHello(peer_idx = p1, local_session_id = 1001u64, remote_session_id = 2001u64, client_boot_count = b1.boot_count, sig_verified = true, tx_key = tx_k, rx_key = rx_k)
                // Now ingest second beacon (e.g., after Machine A cold reboot with boot_count + 1)!
                let (d2, b2) = codec.DecodeHdp2BeaconFromBuffer(buf = borrow! rx_buf_2, offset = 0u32)
                let (i2, p2, reb2) = tbl.IngestHdp2Beacon(beacon = b2)
                let post_state = tbl.GetSessionState(peer_idx = p2)
                let new_boot = tbl.GetBootCount(peer_idx = p2)
                let _ = rx_buf_1.Release()
                let _ = rx_buf_2.Release()
                let _ = tx_key_buf.Release()
                let _ = rx_key_buf.Release()
                let st1 = d1.BitOr(other = i1)
                let st2 = d2.BitOr(other = i2)
                ret (st1, st2, (not reb1) and reb2, post_state, new_boot)
            end

            func EncodePqHandshakeOnChip
                tx_buf : mut io.BufferCap
                id_buf : mut io.BufferCap
                is_server : bool
                session_id : u64
                boot_count : u64
            yields (u16, u32)
                let nid = hjob.ReadHash256FromBuffer(buf = borrow! id_buf, offset = 0u32)
                let f = codec.PqHandshakeFrame with
                    suite_id = codec.SuitePqHybridChaCha()
                    sig_alg = codec.SigAlgHybrid()
                    x25519_len = 32u16
                    mlkem_len = 1184u16
                    proposed_session_id = session_id
                    boot_count = boot_count
                    timestamp_ticks = 5000u64
                    node_id = nid
                    transcript_hash = hjob.MakeHash256(w0 = session_id, w1 = boot_count, w2 = nid.w0, w3 = 0x5051u64)
                end
                let (st, len) = codec.EncodePqHandshakeToBuffer(buf = borrow! tx_buf, is_server_hello = is_server, frame = f, extra_key_bytes = 0u16)
                let _ = tx_buf.Release()
                let _ = id_buf.Release()
                ret (st, len)
            end

            func DecodePqHandshakeOnChip
                rx_buf : mut io.BufferCap
            yields (u16, u8, u64, u64)
                let (st, pkt_kind, frame) = codec.DecodePqHandshakeFromBuffer(buf = borrow! rx_buf)
                let _ = rx_buf.Release()
                ret (st, pkt_kind, frame.proposed_session_id, frame.boot_count)
            end

            // Prepares plaintext ActorSend + CryptoEdgeActor ChaCha20-Poly1305 Seal DMA input buffer directly on silicon!
            func PrepareEncryptedActorSendOnChip
                pt_buf : mut io.BufferCap
                crypto_in_buf : mut io.BufferCap
                key_buf : mut io.BufferCap
                session_id : u64
                packet_seq : u64
                causal_seq : u64
                payload_word : u64
            yields (u16, u32, u32)
                let msg = codec.ActorSendFrame with
                    dst_flip_addr = 0xD570_0001u64
                    src_flip_addr = 0x52C0_0001u64
                    causal_seq = causal_seq
                    reply_token = 77u64
                    body_len = 8u32
                    body_word0 = payload_word
                end
                let pt_len = codec.EncodeActorSendPlaintextToBuffer(buf = borrow! pt_buf, offset = 0u32, msg = msg)
                let hdr = codec.FlipWireHeader with
                    packet_kind = codec.PktSessionData()
                    flags = codec.FlagEncrypted().BitOr(other = codec.FlagUnderlayL2())
                    hop_limit = 8u8
                    session_id = session_id
                    packet_seq = packet_seq
                    payload_len = pt_len.ToU16()
                    src_hint_lo = 0x1122_3344u32
                    src_hint_hi = 0x5566u16
                end
                let key = hjob.ReadHash256FromBuffer(buf = borrow! key_buf, offset = 0u32)
                let (st, crypto_len) = codec.BuildChaChaSealInputBuffer(
                    crypto_in_buf = borrow! crypto_in_buf,
                    key = key,
                    hdr = hdr,
                    plaintext_buf = borrow! pt_buf,
                    pt_offset = 0u32,
                    pt_len = pt_len)
                let _ = pt_buf.Release()
                let _ = crypto_in_buf.Release()
                let _ = key_buf.Release()
                ret (st, pt_len, crypto_len)
            end

            func AssembleFlipPacketOnChip
                nic_tx_buf : mut io.BufferCap
                crypto_out_buf : mut io.BufferCap
                session_id : u64
                packet_seq : u64
                pt_len : u32
            yields (u16, u32)
                let hdr = codec.FlipWireHeader with
                    packet_kind = codec.PktSessionData()
                    flags = codec.FlagEncrypted().BitOr(other = codec.FlagUnderlayL2())
                    hop_limit = 8u8
                    session_id = session_id
                    packet_seq = packet_seq
                    payload_len = pt_len.ToU16()
                    src_hint_lo = 0x1122_3344u32
                    src_hint_hi = 0x5566u16
                end
                let (st, wire_len) = codec.AssembleEncryptedFlipPacketToNicBuffer(
                    nic_tx_buf = borrow! nic_tx_buf,
                    hdr = hdr,
                    crypto_out_buf = borrow! crypto_out_buf,
                    ct_and_tag_len = pt_len + 16u32)
                let _ = nic_tx_buf.Release()
                let _ = crypto_out_buf.Release()
                ret (st, wire_len)
            end

            func PrepareOpenFromNicRxOnChip
                crypto_in_buf : mut io.BufferCap
                key_buf : mut io.BufferCap
                nic_rx_buf : mut io.BufferCap
                rx_offset : u32
            yields (u16, u64, u64, u32)
                let key = hjob.ReadHash256FromBuffer(buf = borrow! key_buf, offset = 0u32)
                let (st, hdr, open_len) = codec.BuildChaChaOpenInputFromNicBuffer(
                    crypto_in_buf = borrow! crypto_in_buf,
                    key = key,
                    nic_rx_buf = borrow! nic_rx_buf,
                    rx_offset = rx_offset)
                let _ = crypto_in_buf.Release()
                let _ = key_buf.Release()
                let _ = nic_rx_buf.Release()
                ret (st, hdr.session_id, hdr.packet_seq, open_len)
            end

            // Decodes two decrypted ActorSend buffers arriving OUT OF ORDER (causal_seq=2 then causal_seq=1)
            // and proves FlipPeerTable buffers #2 (ErrCausalGap) then delivers BOTH in exact causal order when #1 arrives!
            func VerifyOutOfOrderCausalDeliveryOnChip
                pt_second_buf : mut io.BufferCap
                pt_first_buf : mut io.BufferCap
                key_buf : mut io.BufferCap
            yields (u16, u16, u32, u64, u64, u64)
                let tbl = router.NewFlipPeerTable()
                let b = codec.Hdp2Beacon with
                    node_id = hjob.MakeHash256(w0 = 0xAAAAu64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                    boot_count = 1u64
                    udp_port = 4318u16
                    capabilities = 3u32
                    hw_addr = 0xAA01u64
                end
                let (_, pidx, _) = tbl.IngestHdp2Beacon(beacon = b)
                let rx_k = hjob.ReadHash256FromBuffer(buf = borrow! key_buf, offset = 0u32)
                let tx_k = hjob.MakeHash256(w0 = rx_k.w0.BitXor(other = 0x5555u64), w1 = rx_k.w1, w2 = rx_k.w2, w3 = rx_k.w3)
                let _ = tbl.AcceptClientHello(peer_idx = pidx, local_session_id = 555u64, remote_session_id = 666u64, client_boot_count = 1u64, sig_verified = true, tx_key = tx_k, rx_key = rx_k)

                let (d2, msg2) = codec.DecodeActorSendPlaintextFromBuffer(buf = borrow! pt_second_buf, offset = 0u32)
                let (c2_st, c2_del, _) = tbl.RecordCausalActorSend(peer_idx = pidx, causal_seq = msg2.causal_seq)

                let (d1, msg1) = codec.DecodeActorSendPlaintextFromBuffer(buf = borrow! pt_first_buf, offset = 0u32)
                let (c1_st, c1_del, next_exp) = tbl.RecordCausalActorSend(peer_idx = pidx, causal_seq = msg1.causal_seq)

                let _ = pt_second_buf.Release()
                let _ = pt_first_buf.Release()
                let _ = key_buf.Release()
                let ok_c1 = d2.BitOr(other = d1).BitOr(other = c1_st)
                ret (c2_st, ok_c1, c2_del + c1_del, next_exp, msg1.body_word0, msg2.body_word0)
            end

            // Verifies PushBlock HJOB integrity on Machine B and commits directly to persist/hjob_store!
            func VerifyPushBlockOnChip
                hjob_buf : mut io.BufferCap
                digest_buf : mut io.BufferCap
                claimed_hash_buf : mut io.BufferCap
                key_buf : mut io.BufferCap
            yields (u16, u32, u32)
                let tbl = router.NewFlipPeerTable()
                let b = codec.Hdp2Beacon with
                    node_id = hjob.MakeHash256(w0 = 0xAAAAu64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                    boot_count = 1u64
                    udp_port = 4318u16
                    capabilities = 3u32
                    hw_addr = 0xAA01u64
                end
                let (_, pidx, _) = tbl.IngestHdp2Beacon(beacon = b)
                let rx_k = hjob.ReadHash256FromBuffer(buf = borrow! key_buf, offset = 0u32)
                let tx_k = hjob.MakeHash256(w0 = rx_k.w0.BitXor(other = 0x5555u64), w1 = rx_k.w1, w2 = rx_k.w2, w3 = rx_k.w3)
                let _ = tbl.AcceptClientHello(peer_idx = pidx, local_session_id = 555u64, remote_session_id = 666u64, client_boot_count = 1u64, sig_verified = true, tx_key = tx_k, rx_key = rx_k)

                let store = hjob.NewHjobBlockStore()
                let claimed = hjob.ReadHash256FromBuffer(buf = borrow! claimed_hash_buf, offset = 0u32)
                let (st, sec) = tbl.VerifyAndCommitPushBlock(
                    peer_idx = pidx,
                    claimed_hash = claimed,
                    hjob_buf = borrow! hjob_buf,
                    digest_buf = borrow! digest_buf,
                    store = borrow! store)
                let _ = hjob_buf.Release()
                let _ = digest_buf.Release()
                let _ = claimed_hash_buf.Release()
                let _ = key_buf.Release()
                ret (st, sec, store.BlockCount())
            end

            // Exercises RelayBind, RelayForward (hop_limit decrement + hop_limit==0 drop), and HolePunchProbe direct promotion!
            func ExerciseNatRelayAndHolePunchOnChip
                relay_buf : mut io.BufferCap
                opaque_buf : mut io.BufferCap
                key_buf : mut io.BufferCap
                dst_id_buf : mut io.BufferCap
                opaque_len : u32
            yields (u16, u16, u8, u64, u32, bool)
                let relay_tbl = router.NewFlipPeerTable()
                let key = hjob.ReadHash256FromBuffer(buf = borrow! key_buf, offset = 0u32)
                let dst_id = hjob.ReadHash256FromBuffer(buf = borrow! dst_id_buf, offset = 0u32)
                let src_b = codec.Hdp2Beacon with node_id = hjob.MakeHash256(w0 = 0xA1u64, w1 = 1u64, w2 = 0u64, w3 = 0u64), boot_count = 1u64, udp_port = 4318u16, capabilities = 3u32, hw_addr = 0x1001u64 end
                let dst_b = codec.Hdp2Beacon with node_id = dst_id, boot_count = 1u64, udp_port = 4319u16, capabilities = 3u32, hw_addr = 0x2002u64 end
                let (_, p_src, _) = relay_tbl.IngestHdp2Beacon(beacon = src_b)
                let (_, p_dst, _) = relay_tbl.IngestHdp2Beacon(beacon = dst_b)
                let key2 = hjob.MakeHash256(w0 = key.w0.BitXor(other = 0xA5A5u64), w1 = key.w1, w2 = key.w2, w3 = key.w3)
                let _ = relay_tbl.AcceptClientHello(peer_idx = p_src, local_session_id = 10u64, remote_session_id = 11u64, client_boot_count = 1u64, sig_verified = true, tx_key = key, rx_key = key2)
                let _ = relay_tbl.AcceptClientHello(peer_idx = p_dst, local_session_id = 20u64, remote_session_id = 21u64, client_boot_count = 1u64, sig_verified = true, tx_key = key, rx_key = key2)

                let env = codec.RelayEnvelope with
                    frame_type = codec.InnerRelayForward()
                    target_node_id = dst_id
                    nonce_or_lease = 9001u64
                    candidate_ipv4 = 0xC0A8_010Au32
                    candidate_port = 4318u16
                    hop_limit = 1u8
                    opaque_len = opaque_len
                end
                let (enc_st, wire_len) = codec.EncodeRelayEnvelopeToBuffer(buf = borrow! relay_buf, offset = 0u32, env = env, opaque_src_buf = borrow! opaque_buf, copy_opaque = true)
                var dec_st : u16 = 0x8304u16
                var rt_st : u16 = 0x8304u16
                var next_hop : u8 = 9u8
                var dst_hw : u64 = 0u64
                if enc_st == 0u16 then
                    let (d_st, dec_env) = codec.DecodeRelayEnvelopeFromBuffer(buf = borrow! relay_buf, offset = 0u32)
                    let (r_st, _, nh, dhw) = relay_tbl.RouteRelayForward(src_peer_idx = p_src, env = dec_env)
                    dec_st = d_st
                    rt_st = r_st
                    next_hop = nh
                    dst_hw = dhw
                end

                // Negative control: hop_limit == 0 MUST fail closed with ErrHopLimitExceeded (0x8305)!
                let zero_env = codec.RelayEnvelope with
                    frame_type = codec.InnerRelayForward()
                    target_node_id = dst_id
                    nonce_or_lease = 9001u64
                    candidate_ipv4 = 0u32
                    candidate_port = 0u16
                    hop_limit = 0u8
                    opaque_len = 16u32
                end
                let (zero_st, _, _, _) = relay_tbl.RouteRelayForward(src_peer_idx = p_src, env = zero_env)

                // Bind relay path, initiate authenticated HolePunchProbe nonce, then promote back to direct path!
                let b_st = relay_tbl.BindRelayPath(target_peer_idx = p_dst, relay_idx = p_src)
                let i_hp = relay_tbl.InitiateHolePunch(target_peer_idx = p_dst, punch_nonce = 0x7788_99AAu64)
                let p_st = relay_tbl.PromoteDirectPath(target_peer_idx = p_dst, verified_probe_nonce = 0x7788_99AAu64)
                let direct_ok = (((b_st == 0u16) and (i_hp == 0u16)) and (p_st == 0u16)) and (relay_tbl.direct_reachable[p_dst] == 1u8)

                let _ = relay_buf.Release()
                let _ = opaque_buf.Release()
                let _ = key_buf.Release()
                let _ = dst_id_buf.Release()
                ret (enc_st.BitOr(other = dec_st).BitOr(other = rt_st), zero_st, next_hop, dst_hw, wire_len, direct_ok)
            end

            // Exhaustive security negative controls in native Verdandi:
            // Replay (duplicate + >256 old), unauthenticated SessionData, cleartext flag reject, boot_count regression!
            func ExerciseSecurityNegativeControlsOnChip yields (u16, u16, u16, u16, u16, u16)
                let tbl = router.NewFlipPeerTable()
                let nid = hjob.MakeHash256(w0 = 0x5EC1u64, w1 = 2u64, w2 = 3u64, w3 = 4u64)
                let b = codec.Hdp2Beacon with node_id = nid, boot_count = 5u64, udp_port = 4318u16, capabilities = 3u32, hw_addr = 0x9999u64 end
                let (_, pidx, _) = tbl.IngestHdp2Beacon(beacon = b)

                // 1. SessionData before handshake MUST fail with ErrUnauthenticated (0x8301).
                let hdr_ok = codec.FlipWireHeader with packet_kind = 4u8, flags = 1u16, hop_limit = 4u8, session_id = 777u64, packet_seq = 1u64, payload_len = 16u16, src_hint_lo = 0u32, src_hint_hi = 0u16 end
                let st_unauth = tbl.ValidateInboundSessionHeader(peer_idx = pidx, hdr = hdr_ok)

                // Establish session with distinct directional keys (tx_key != rx_key).
                let k_tx = hjob.MakeHash256(w0 = 1u64, w1 = 2u64, w2 = 3u64, w3 = 4u64)
                let k_rx = hjob.MakeHash256(w0 = 5u64, w1 = 6u64, w2 = 7u64, w3 = 8u64)
                let _ = tbl.AcceptClientHello(peer_idx = pidx, local_session_id = 777u64, remote_session_id = 888u64, client_boot_count = 5u64, sig_verified = true, tx_key = k_tx, rx_key = k_rx)

                // 2. Cleartext SessionData (FlagEncrypted=0) MUST fail with ErrUnauthenticated (0x8301).
                let hdr_clear = codec.FlipWireHeader with packet_kind = 4u8, flags = 8u16, hop_limit = 4u8, session_id = 777u64, packet_seq = 1u64, payload_len = 16u16, src_hint_lo = 0u32, src_hint_hi = 0u16 end
                let st_clear = tbl.ValidateInboundSessionHeader(peer_idx = pidx, hdr = hdr_clear)

                // 3. Duplicate packet_seq replay MUST fail with ErrReplayDetected (0x8302).
                let _ = tbl.CommitReplayWindow(peer_idx = pidx, packet_seq = 10u64)
                let st_dup_replay = tbl.CommitReplayWindow(peer_idx = pidx, packet_seq = 10u64)

                // 4. Advance beyond 256-packet window -> seq=10 is now >256 old -> ErrReplayDetected (0x8302).
                let _ = tbl.CommitReplayWindow(peer_idx = pidx, packet_seq = 300u64)
                let st_old_replay = tbl.CommitReplayWindow(peer_idx = pidx, packet_seq = 10u64)

                // 5. Boot count regression (boot_count=4 < known=5) MUST fail with ErrBootCountRegression (0x8309).
                let b_old = codec.Hdp2Beacon with node_id = nid, boot_count = 4u64, udp_port = 4318u16, capabilities = 3u32, hw_addr = 0x9999u64 end
                let (st_boot_reg, _, _) = tbl.IngestHdp2Beacon(beacon = b_old)

                // 6. Closed session MUST reject subsequent SessionData with ErrUnauthenticated (0x8301).
                let _ = tbl.CloseSession(peer_idx = pidx)
                let hdr_after_close = codec.FlipWireHeader with packet_kind = 4u8, flags = 1u16, hop_limit = 4u8, session_id = 777u64, packet_seq = 301u64, payload_len = 16u16, src_hint_lo = 0u32, src_hint_hi = 0u16 end
                let st_closed = tbl.ValidateInboundSessionHeader(peer_idx = pidx, hdr = hdr_after_close)

                ret (st_unauth, st_clear, st_dup_replay, st_old_replay, st_boot_reg, st_closed)
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativeNetworkCatalog.CompileAndLinkWithNetwork(
            driver,
            driverNamespace: "flip_cluster_driver",
            extraRootTemplates:
            [
                "Main",
                "ProbeHardware",
                "StageDirectionalKdfOnChip",
                "EncodeHdp2OnChip",
                "DecodeAndIngestHdp2WithRebootCheck",
                "EncodePqHandshakeOnChip",
                "DecodePqHandshakeOnChip",
                "PrepareEncryptedActorSendOnChip",
                "AssembleFlipPacketOnChip",
                "PrepareOpenFromNicRxOnChip",
                "VerifyOutOfOrderCausalDeliveryOnChip",
                "VerifyPushBlockOnChip",
                "ExerciseNatRelayAndHolePunchOnChip",
                "ExerciseSecurityNegativeControlsOnChip",
                "DeviceCap__Release",
                "BufferCap__Release",
            ]);
        return linked.Container!;
    });

    [Fact]
    public void TwoNode_NativeOnChip_FlipCluster_Hdp2_PqHandshake_EncryptedActorSend_PushBlock_And_ColdReboot()
    {
        var container = ClusterContainer.Value;
        var vswitch = new VirtualSwitchBackend();
        const ulong hwA = 0x0200_0000_0000_000AUL;
        const ulong hwB = 0x0200_0000_0000_000BUL;

        using var machineA = new NativeFlipMachine(container, hwA, nodeIdSeed: 0xAA01UL, bootCount: 1UL, vswitch, rngSeed: 1001);
        using var machineB = new NativeFlipMachine(container, hwB, nodeIdSeed: 0xBB01UL, bootCount: 1UL, vswitch, rngSeed: 2002);

        // 0. Live @tcb_io_send hardware probe on BOTH 8x8 BSP chips!
        var probeIdx = NativeChipHarness.FindTemplate(container, "ProbeHardware");
        var probeA = NativeChipHarness.RunTemplateOnTile0(
            machineA.Sim,
            probeIdx,
            [
                NativeChipHarness.BuildDeviceCapArg(machineA.Sim, machineA.DeviceCapTag, machineA.Nic.ActorId, (ushort)DeviceKind.NetworkInterface, CapPermissions.All),
                NativeChipHarness.BuildDeviceCapArg(machineA.Sim, machineA.DeviceCapTag, machineA.Crypto.ActorId, (ushort)DeviceKind.CryptoEngine, CapPermissions.All),
                NativeChipHarness.BuildDeviceCapArg(machineA.Sim, machineA.DeviceCapTag, machineA.Entropy.ActorId, (ushort)DeviceKind.Entropy, CapPermissions.All),
                NativeChipHarness.BuildDeviceCapArg(machineA.Sim, machineA.DeviceCapTag, DeviceDirectoryEdgeActor.ClockActorId, (ushort)DeviceKind.Clock, CapPermissions.Send | CapPermissions.Read),
            ]);
        Assert.Equal(hwA, probeA.Left!.AsU64());
        Assert.Equal((ulong)CryptoAlgorithmMask.All, probeA.Right!.Left!.AsU64());
        Assert.Equal(32UL, probeA.Right!.Right!.Left!.AsU64());
        Assert.True(machineA.Entropy.TotalBytesGenerated >= 32UL);

        // 1. Machine A encodes "HDP2" discovery beacon (boot_count=1) natively on-chip -> broadcasts over NicEdgeActor (0x88F1) -> Machine B receives!
        Assert.True(machineA.Bus.Buffers.TryWriteComputeBytes(machineA.PlaintextBuf, 0, machineA.NodeId, out _));
        machineA.Sim.GetTile(0).ResetTileGraph();
        var encHdp2Idx = NativeChipHarness.FindTemplate(container, "EncodeHdp2OnChip");
        var hdp2Len1 = NativeChipHarness.RunTemplateOnTile0(
            machineA.Sim,
            encHdp2Idx,
            [
                NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.TxBuf),
                NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.PlaintextBuf),
                machineA.Sim.GetTile(0).AllocateNum64U64Node(1UL),
                machineA.Sim.GetTile(0).AllocateImmU32Node(4318u),
                machineA.Sim.GetTile(0).AllocateNum64U64Node(hwA),
            ]).AsU32();
        Assert.Equal(64u, hdp2Len1);
        machineA.TransmitOnNic(NicConstants.BroadcastAddress, NicProtocolTags.LinkDiscovery, (ushort)hdp2Len1);
        var rxHdp2Boot1 = machineB.DequeueRxFrame();
        Assert.Equal(NicProtocolTags.LinkDiscovery, rxHdp2Boot1.Header.ProtocolTag);
        Assert.Equal(hwA, rxHdp2Boot1.Header.SrcAddr);

        // 2. 1-RTT Hybrid Post-Quantum Handshake (X25519 + ML-KEM-768 + Ed25519 + ML-DSA-65) across VirtualSwitchBackend (0x88F0)!
        var xA = machineA.Bus.Send(machineA.CryptoCap, CryptoCommandIds.X25519Keygen, CryptoDispatchMode.Inline);
        var kemA = machineA.Bus.Send(machineA.CryptoCap, CryptoCommandIds.MlKem768Keygen, CryptoDispatchMode.Inline);
        var (kemAPub, kemAPriv) = CryptoWireCodec.DecodeLengthPrefixedKeyPair(kemA.PayloadBytes.Span);

        machineA.Sim.GetTile(0).ResetTileGraph();
        var encHsIdx = NativeChipHarness.FindTemplate(container, "EncodePqHandshakeOnChip");
        var decHsIdx = NativeChipHarness.FindTemplate(container, "DecodePqHandshakeOnChip");
        var chOut = NativeChipHarness.RunTemplateOnTile0(
            machineA.Sim,
            encHsIdx,
            [
                NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.TxBuf),
                NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.PlaintextBuf),
                machineA.Sim.GetTile(0).AllocateImmU32Node(0u), // is_server = false (ClientHello)
                machineA.Sim.GetTile(0).AllocateNum64U64Node(0xA001UL),
                machineA.Sim.GetTile(0).AllocateNum64U64Node(1UL),
            ]);
        Assert.Equal((ushort)0, chOut.Left!.AsU16());
        var chLen = chOut.Right!.AsU32();
        var chTranscript = new byte[chLen];
        Assert.True(machineA.Bus.Buffers.TryReadComputeBytes(machineA.TxBuf, 0, chTranscript, out _));
        var (chEdSig, chDsaSig) = machineA.SignHybridTranscript(chTranscript);
        machineA.TransmitOnNic(hwB, NicProtocolTags.Flip, (ushort)chLen);

        // Machine B receives ClientHello over NicEdgeActor, decodes natively on-chip, verifies hybrid Ed25519 + ML-DSA-65, runs X25519Dh + MlKem768Encap!
        var rxCh = machineB.DequeueRxFrame();
        Assert.Equal(NicProtocolTags.Flip, rxCh.Header.ProtocolTag);
        machineB.Sim.GetTile(0).ResetTileGraph();
        var decChOut = NativeChipHarness.RunTemplateOnTile0(
            machineB.Sim,
            decHsIdx,
            [NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, rxCh.Buffer)]);
        Assert.Equal((ushort)0, decChOut.Left!.AsU16());
        Assert.Equal((byte)1, decChOut.Right!.Left!.AsU8()); // PktHandshakeInit
        Assert.Equal(0xA001UL, decChOut.Right!.Right!.Left!.AsU64());
        var rxChBytes = new byte[rxCh.Header.PayloadLength];
        Assert.True(machineB.Bus.Buffers.TryReadComputeBytes(rxCh.Buffer, 0, rxChBytes, out _));
        Assert.True(machineB.VerifyPeerHybridTranscript(machineA.Ed25519Pub, machineA.MlDsa65Pub, chEdSig, chDsaSig, rxChBytes));
        machineB.RepostRxBuffer(rxCh.Buffer);

        var xB = machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.X25519Keygen, CryptoDispatchMode.Inline);
        var dhB = machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.X25519Dh, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeX25519Dh(xB.PayloadBytes.Span.Slice(32, 32), xA.PayloadBytes.Span[..32]));
        var encapB = machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.MlKem768Encap, CryptoDispatchMode.Inline, kemAPub);
        Assert.True(dhB.Succeeded && encapB.Succeeded);
        var kemCt = encapB.PayloadBytes.Span[..CryptoWireCodec.MlKem768CiphertextLength].ToArray();
        var ssKemB = encapB.PayloadBytes.Span.Slice(CryptoWireCodec.MlKem768CiphertextLength, CryptoWireCodec.MlKem768SharedSecretLength).ToArray();
        var sessionKeyB = machineB.DeriveHybridPqSessionKey(dhB.PayloadBytes.Span, ssKemB, transcriptTag: 0xA001_B001UL);

        // Machine B encodes ServerHello natively on-chip and transmits back to Machine A!
        Assert.True(machineB.Bus.Buffers.TryWriteComputeBytes(machineB.PlaintextBuf, 0, machineB.NodeId, out _));
        machineB.Sim.GetTile(0).ResetTileGraph();
        var shOut = NativeChipHarness.RunTemplateOnTile0(
            machineB.Sim,
            encHsIdx,
            [
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, machineB.TxBuf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, machineB.PlaintextBuf),
                machineB.Sim.GetTile(0).AllocateImmU32Node(1u), // is_server = true (ServerHello)
                machineB.Sim.GetTile(0).AllocateNum64U64Node(0xB001UL),
                machineB.Sim.GetTile(0).AllocateNum64U64Node(1UL),
            ]);
        Assert.Equal((ushort)0, shOut.Left!.AsU16());
        var shLen = shOut.Right!.AsU32();
        var shTranscript = new byte[shLen];
        Assert.True(machineB.Bus.Buffers.TryReadComputeBytes(machineB.TxBuf, 0, shTranscript, out _));
        var (shEdSig, shDsaSig) = machineB.SignHybridTranscript(shTranscript);
        machineB.TransmitOnNic(hwA, NicProtocolTags.Flip, (ushort)shLen);

        // Machine A receives ServerHello, verifies hybrid Ed25519 + ML-DSA-65, runs X25519Dh + MlKem768Decap -> IDENTICAL PQ session key!
        var rxSh = machineA.DequeueRxFrame();
        var rxShBytes = new byte[rxSh.Header.PayloadLength];
        Assert.True(machineA.Bus.Buffers.TryReadComputeBytes(rxSh.Buffer, 0, rxShBytes, out _));
        Assert.True(machineA.VerifyPeerHybridTranscript(machineB.Ed25519Pub, machineB.MlDsa65Pub, shEdSig, shDsaSig, rxShBytes));
        machineA.RepostRxBuffer(rxSh.Buffer);

        var dhA = machineA.Bus.Send(machineA.CryptoCap, CryptoCommandIds.X25519Dh, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeX25519Dh(xA.PayloadBytes.Span.Slice(32, 32), xB.PayloadBytes.Span[..32]));
        var decapA = machineA.Bus.Send(machineA.CryptoCap, CryptoCommandIds.MlKem768Decap, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeMlKem768Decap(kemAPriv, kemCt));
        Assert.True(dhA.Succeeded && decapA.Succeeded);
        var sessionKeyA = machineA.DeriveHybridPqSessionKey(dhA.PayloadBytes.Span, decapA.PayloadBytes.Span, transcriptTag: 0xA001_B001UL);
        Assert.Equal(sessionKeyB, sessionKeyA);

        // Derive SEPARATE directional ChaCha20-Poly1305 keys ("I->R" and "R->I") natively on-chip + CryptoEdgeActor SHA-256!
        Assert.True(BufferCap.TryReadFrom(machineA.Bus.Send(machineA.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var masterBufA));
        Assert.True(BufferCap.TryReadFrom(machineA.Bus.Send(machineA.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var kdfInBufA));
        Assert.True(BufferCap.TryReadFrom(machineA.Bus.Send(machineA.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var keyI2RBufA));
        Assert.True(BufferCap.TryReadFrom(machineA.Bus.Send(machineA.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var keyR2IBufA));
        Assert.True(machineA.Bus.Buffers.TryWriteComputeBytes(masterBufA, 0, sessionKeyA, out _));

        var stageKdfIdx = NativeChipHarness.FindTemplate(container, "StageDirectionalKdfOnChip");
        byte[] DeriveDirectionalOnChip(bool isI2R, BufferCap dstKeyBuf)
        {
            var t0 = machineA.Sim.GetTile(0);
            t0.ResetTileGraph();
            var kdfOut = NativeChipHarness.RunTemplateOnTile0(
                machineA.Sim,
                stageKdfIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, kdfInBufA),
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, masterBufA),
                    t0.AllocateImmU32Node(isI2R ? 1u : 0u),
                ]);
            Assert.Equal((ushort)0, kdfOut.Left!.AsU16());
            Assert.Equal(48u, kdfOut.Right!.AsU32());
            var hResp = machineA.Bus.Send(
                machineA.CryptoCap,
                CryptoCommandIds.Sha256,
                CryptoDispatchMode.DmaBuffers,
                new CryptoDmaEnvelope(kdfInBufA, 0, 48, dstKeyBuf, 0, 64).Encode());
            Assert.True(hResp.Succeeded);
            var keyBytes = new byte[32];
            Assert.True(machineA.Bus.Buffers.TryReadComputeBytes(dstKeyBuf, 0, keyBytes, out _));
            return keyBytes;
        }

        var keyI2R = DeriveDirectionalOnChip(isI2R: true, keyI2RBufA);
        var keyR2I = DeriveDirectionalOnChip(isI2R: false, keyR2IBufA);
        Assert.NotEqual(keyI2R, keyR2I); // Directional keys MUST NEVER be identical!

        // 3. Machine A seals with tx_key = keyI2R (Machine B opens with rx_key = keyI2R),
        //    AND Machine B seals reply B -> A ALSO at packet_seq = 1 with tx_key = keyR2I (Machine A opens with rx_key = keyR2I)!
        Assert.True(BufferCap.TryReadFrom(machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var keyI2RBufB));
        Assert.True(BufferCap.TryReadFrom(machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var keyR2IBufB));
        Assert.True(machineB.Bus.Buffers.TryWriteComputeBytes(keyI2RBufB, 0, keyI2R, out _));
        Assert.True(machineB.Bus.Buffers.TryWriteComputeBytes(keyR2IBufB, 0, keyR2I, out _));
        var keyBufA = keyI2RBufA;
        var keyBufB = keyI2RBufB;

        var prepSendIdx = NativeChipHarness.FindTemplate(container, "PrepareEncryptedActorSendOnChip");
        var asmPktIdx = NativeChipHarness.FindTemplate(container, "AssembleFlipPacketOnChip");
        var prepOpenIdx = NativeChipHarness.FindTemplate(container, "PrepareOpenFromNicRxOnChip");

        void SendEncryptedActorMsg(ulong pktSeq, ulong causalSeq, ulong word)
        {
            var t0 = machineA.Sim.GetTile(0);
            t0.ResetTileGraph();
            var prep = NativeChipHarness.RunTemplateOnTile0(
                machineA.Sim,
                prepSendIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.PlaintextBuf),
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.CryptoInBuf),
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, keyBufA),
                    t0.AllocateNum64U64Node(0xB001UL),
                    t0.AllocateNum64U64Node(pktSeq),
                    t0.AllocateNum64U64Node(causalSeq),
                    t0.AllocateNum64U64Node(word),
                ]);
            Assert.Equal((ushort)0, prep.Left!.AsU16());
            var ptLen = prep.Right!.Left!.AsU32();
            var sealInLen = prep.Right!.Right!.AsU32();
            var sealResp = machineA.Bus.Send(
                machineA.CryptoCap,
                CryptoCommandIds.ChaCha20Poly1305Seal,
                CryptoDispatchMode.DmaBuffers,
                new CryptoDmaEnvelope(machineA.CryptoInBuf, 0, sealInLen, machineA.CryptoOutBuf, 0, 1024).Encode());
            Assert.True(sealResp.Succeeded, $"ChaChaSeal failed: err=0x{sealResp.ErrorCode:X4}, ptLen={ptLen}, sealInLen={sealInLen}");

            t0.ResetTileGraph();
            var asm = NativeChipHarness.RunTemplateOnTile0(
                machineA.Sim,
                asmPktIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.TxBuf),
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.CryptoOutBuf),
                    t0.AllocateNum64U64Node(0xB001UL),
                    t0.AllocateNum64U64Node(pktSeq),
                    t0.AllocateImmU32Node(ptLen),
                ]);
            Assert.Equal((ushort)0, asm.Left!.AsU16());
            machineA.TransmitOnNic(hwB, NicProtocolTags.Flip, (ushort)asm.Right!.AsU32());
        }

        SendEncryptedActorMsg(pktSeq: 1UL, causalSeq: 1UL, word: 0x1111_AAAA_2222_BBBBUL);
        SendEncryptedActorMsg(pktSeq: 2UL, causalSeq: 2UL, word: 0x3333_CCCC_4444_DDDDUL);

        var rxMsg1 = machineB.DequeueRxFrame();
        var rxMsg2 = machineB.DequeueRxFrame();

        // Decrypt BOTH on Machine B via native Verdandi + live CryptoEdgeActor.ChaCha20Poly1305Open!
        Assert.True(BufferCap.TryReadFrom(machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var decPt1Buf));
        Assert.True(BufferCap.TryReadFrom(machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var decPt2Buf));

        void DecryptOnMachineB(RxBufferFrameEvent rx, BufferCap dstPtBuf)
        {
            var t0 = machineB.Sim.GetTile(0);
            t0.ResetTileGraph();
            var openPrep = NativeChipHarness.RunTemplateOnTile0(
                machineB.Sim,
                prepOpenIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, machineB.CryptoInBuf),
                    NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, keyBufB),
                    NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, rx.Buffer),
                    t0.AllocateImmU32Node(0u),
                ]);
            Assert.Equal((ushort)0, openPrep.Left!.AsU16());
            var openInLen = openPrep.Right!.Right!.Right!.AsU32();
            var openResp = machineB.Bus.Send(
                machineB.CryptoCap,
                CryptoCommandIds.ChaCha20Poly1305Open,
                CryptoDispatchMode.DmaBuffers,
                new CryptoDmaEnvelope(machineB.CryptoInBuf, 0, openInLen, dstPtBuf, 0, 256).Encode());
            Assert.True(openResp.Succeeded);
        }

        // Negative control BEFORE valid decrypt: tamper 1 bit in rxMsg1 AAD header -> CryptoEdgeActor MUST fail closed!
        var hdrByte = new byte[1];
        Assert.True(machineB.Bus.Buffers.TryReadComputeBytes(rxMsg1.Buffer, 6, hdrByte, out _));
        hdrByte[0] ^= 0x01;
        Assert.True(machineB.Bus.Buffers.TryWriteComputeBytes(rxMsg1.Buffer, 6, hdrByte, out _));
        machineB.Sim.GetTile(0).ResetTileGraph();
        var tamperPrep = NativeChipHarness.RunTemplateOnTile0(
            machineB.Sim,
            prepOpenIdx,
            [
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, machineB.CryptoInBuf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, keyBufB),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, rxMsg1.Buffer),
                machineB.Sim.GetTile(0).AllocateImmU32Node(0u),
            ]);
        Assert.False(machineB.Bus.Send(
            machineB.CryptoCap,
            CryptoCommandIds.ChaCha20Poly1305Open,
            CryptoDispatchMode.DmaBuffers,
            new CryptoDmaEnvelope(machineB.CryptoInBuf, 0, tamperPrep.Right!.Right!.Right!.AsU32(), decPt1Buf, 0, 256).Encode()).Succeeded);
        // Restore bit and decrypt both cleanly!
        hdrByte[0] ^= 0x01;
        Assert.True(machineB.Bus.Buffers.TryWriteComputeBytes(rxMsg1.Buffer, 6, hdrByte, out _));

        DecryptOnMachineB(rxMsg1, decPt1Buf);
        DecryptOnMachineB(rxMsg2, decPt2Buf);
        machineB.RepostRxBuffer(rxMsg1.Buffer);
        machineB.RepostRxBuffer(rxMsg2.Buffer);

        // Bidirectional directional-key check: Machine B sends B -> A ALSO at packet_seq = 1 using tx_key = keyR2I!
        {
            var t0B = machineB.Sim.GetTile(0);
            t0B.ResetTileGraph();
            var prepB = NativeChipHarness.RunTemplateOnTile0(
                machineB.Sim,
                prepSendIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, machineB.PlaintextBuf),
                    NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, machineB.CryptoInBuf),
                    NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, keyR2IBufB),
                    t0B.AllocateNum64U64Node(0xA001UL),
                    t0B.AllocateNum64U64Node(1UL), // packet_seq == 1 in reverse direction (safe because keyR2I != keyI2R!)
                    t0B.AllocateNum64U64Node(1UL),
                    t0B.AllocateNum64U64Node(0xBEEF_CAFE_7777_8888UL),
                ]);
            Assert.Equal((ushort)0, prepB.Left!.AsU16());
            var ptLenB = prepB.Right!.Left!.AsU32();
            var sealLenB = prepB.Right!.Right!.AsU32();
            Assert.True(machineB.Bus.Send(
                machineB.CryptoCap,
                CryptoCommandIds.ChaCha20Poly1305Seal,
                CryptoDispatchMode.DmaBuffers,
                new CryptoDmaEnvelope(machineB.CryptoInBuf, 0, sealLenB, machineB.CryptoOutBuf, 0, 1024).Encode()).Succeeded);

            t0B.ResetTileGraph();
            var asmB = NativeChipHarness.RunTemplateOnTile0(
                machineB.Sim,
                asmPktIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, machineB.TxBuf),
                    NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, machineB.CryptoOutBuf),
                    t0B.AllocateNum64U64Node(0xA001UL),
                    t0B.AllocateNum64U64Node(1UL),
                    t0B.AllocateImmU32Node(ptLenB),
                ]);
            Assert.Equal((ushort)0, asmB.Left!.AsU16());
            machineB.TransmitOnNic(hwA, NicProtocolTags.Flip, (ushort)asmB.Right!.AsU32());
            var rxReplyOnA = machineA.DequeueRxFrame();

            // Negative control: opening B -> A with wrong directional key (keyI2R) MUST fail!
            Assert.True(BufferCap.TryReadFrom(machineA.Bus.Send(machineA.CryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var decReplyOnA));
            machineA.Sim.GetTile(0).ResetTileGraph();
            var wrongDirPrep = NativeChipHarness.RunTemplateOnTile0(
                machineA.Sim,
                prepOpenIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.CryptoInBuf),
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, keyI2RBufA),
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, rxReplyOnA.Buffer),
                    machineA.Sim.GetTile(0).AllocateImmU32Node(0u),
                ]);
            Assert.False(machineA.Bus.Send(
                machineA.CryptoCap,
                CryptoCommandIds.ChaCha20Poly1305Open,
                CryptoDispatchMode.DmaBuffers,
                new CryptoDmaEnvelope(machineA.CryptoInBuf, 0, wrongDirPrep.Right!.Right!.Right!.AsU32(), decReplyOnA, 0, 256).Encode()).Succeeded);

            // Opening B -> A with matching directional rx_key (keyR2I) MUST succeed!
            machineA.Sim.GetTile(0).ResetTileGraph();
            var okDirPrep = NativeChipHarness.RunTemplateOnTile0(
                machineA.Sim,
                prepOpenIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.CryptoInBuf),
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, keyR2IBufA),
                    NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, rxReplyOnA.Buffer),
                    machineA.Sim.GetTile(0).AllocateImmU32Node(0u),
                ]);
            Assert.Equal((ushort)0, okDirPrep.Left!.AsU16());
            Assert.True(machineA.Bus.Send(
                machineA.CryptoCap,
                CryptoCommandIds.ChaCha20Poly1305Open,
                CryptoDispatchMode.DmaBuffers,
                new CryptoDmaEnvelope(machineA.CryptoInBuf, 0, okDirPrep.Right!.Right!.Right!.AsU32(), decReplyOnA, 0, 256).Encode()).Succeeded);
            machineA.RepostRxBuffer(rxReplyOnA.Buffer);
        }

        // Feed msg2 BEFORE msg1 into Machine B's native Verdandi causal router -> buffers #2 (ErrCausalGap), then drains BOTH on #1!
        machineB.Sim.GetTile(0).ResetTileGraph();
        var causalOut = NativeChipHarness.RunTemplateOnTile0(
            machineB.Sim,
            NativeChipHarness.FindTemplate(container, "VerifyOutOfOrderCausalDeliveryOnChip"),
            [
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, decPt2Buf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, decPt1Buf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, keyBufB),
            ]);
        Assert.Equal((ushort)0x8303, causalOut.Left!.AsU16()); // ErrCausalGap on msg2 arriving first!
        Assert.Equal((ushort)0, causalOut.Right!.Left!.AsU16()); // Clean delivery on msg1!
        Assert.Equal(2u, causalOut.Right!.Right!.Left!.AsU32()); // Both messages delivered!
        Assert.Equal(3UL, causalOut.Right!.Right!.Right!.Left!.AsU64()); // Next expected causal_seq == 3!
        Assert.Equal(0x1111_AAAA_2222_BBBBUL, causalOut.Right!.Right!.Right!.Right!.Left!.AsU64());
        Assert.Equal(0x3333_CCCC_4444_DDDDUL, causalOut.Right!.Right!.Right!.Right!.Right!.AsU64());

        // 4. PushBlock verification: valid HJOB commits to Machine B's persist/hjob_store; 1-bit corrupt HJOB rejected with ErrBlockVerifyFailed (0x830B)!
        Assert.True(BufferCap.TryReadFrom(machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var hjobBuf));
        Assert.True(BufferCap.TryReadFrom(machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var digBuf));
        Assert.True(BufferCap.TryReadFrom(machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var claimedBuf));
        var hjobEnvelope = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(hjobEnvelope.AsSpan(0, 4), 0x424F_4A48u); // "HJOB"
        hjobEnvelope[4] = 1; // version
        hjobEnvelope[5] = 1; // sha256
        hjobEnvelope[6] = 1; // RawLeaf
        hjobEnvelope[7] = 0; // flags=0
        BinaryPrimitives.WriteUInt32LittleEndian(hjobEnvelope.AsSpan(12, 4), 32u); // payload_len
        BinaryPrimitives.WriteUInt64LittleEndian(hjobEnvelope.AsSpan(16, 8), 32UL);
        hjobEnvelope[32] = 0x42;
        // Normative SPEC-NETWORK-CONTENT-ADDRESSING Section 1 domain prefix: "HERMJOLL-OBJ-V1\0" || hjobEnvelope!
        var domainPrefixed = new byte[16 + hjobEnvelope.Length];
        "HERMJOLL-OBJ-V1\0"u8.CopyTo(domainPrefixed);
        hjobEnvelope.CopyTo(domainPrefixed.AsSpan(16));
        var hjobSha = machineB.Bus.Send(machineB.CryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.Inline, domainPrefixed);
        Assert.True(hjobSha.Succeeded);
        Assert.True(machineB.Bus.Buffers.TryWriteComputeBytes(hjobBuf, 0, hjobEnvelope, out _));
        Assert.True(machineB.Bus.Buffers.TryWriteComputeBytes(digBuf, 0, hjobSha.PayloadBytes.Span, out _));
        Assert.True(machineB.Bus.Buffers.TryWriteComputeBytes(claimedBuf, 0, hjobSha.PayloadBytes.Span, out _));

        machineB.Sim.GetTile(0).ResetTileGraph();
        var pushOk = NativeChipHarness.RunTemplateOnTile0(
            machineB.Sim,
            NativeChipHarness.FindTemplate(container, "VerifyPushBlockOnChip"),
            [
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, hjobBuf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, digBuf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, claimedBuf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, keyBufB),
            ]);
        Assert.Equal((ushort)0, pushOk.Left!.AsU16());
        Assert.Equal(4u, pushOk.Right!.Left!.AsU32()); // Sector 4 allocated!
        Assert.Equal(1u, pushOk.Right!.Right!.AsU32()); // 1 block committed!

        // Corrupt 1 bit in computed digest -> ErrBlockVerifyFailed (0x830B) and 0 blocks committed!
        var badDig = hjobSha.PayloadBytes.ToArray();
        badDig[0] ^= 0x80;
        Assert.True(machineB.Bus.Buffers.TryWriteComputeBytes(digBuf, 0, badDig, out _));
        machineB.Sim.GetTile(0).ResetTileGraph();
        var pushBad = NativeChipHarness.RunTemplateOnTile0(
            machineB.Sim,
            NativeChipHarness.FindTemplate(container, "VerifyPushBlockOnChip"),
            [
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, hjobBuf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, digBuf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, claimedBuf),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, keyBufB),
            ]);
        Assert.Equal((ushort)0x830B, pushBad.Left!.AsU16());
        Assert.Equal(0u, pushBad.Right!.Right!.AsU32()); // Zero store pollution!

        // 5. Machine A cold reboot (boot_count bumped 1 -> 2) -> broadcasts new HDP2 -> Machine B detects reboot & resets stale session!
        Assert.True(machineA.Bus.Buffers.TryWriteComputeBytes(machineA.PlaintextBuf, 0, machineA.NodeId, out _));
        machineA.Sim.GetTile(0).ResetTileGraph();
        var hdp2Len2 = NativeChipHarness.RunTemplateOnTile0(
            machineA.Sim,
            encHdp2Idx,
            [
                NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.TxBuf),
                NativeChipHarness.BuildBufferCapArg(machineA.Sim, machineA.BufferCapTag, machineA.PlaintextBuf),
                machineA.Sim.GetTile(0).AllocateNum64U64Node(2UL), // boot_count bumped!
                machineA.Sim.GetTile(0).AllocateImmU32Node(4318u),
                machineA.Sim.GetTile(0).AllocateNum64U64Node(hwA),
            ]).AsU32();
        machineA.TransmitOnNic(NicConstants.BroadcastAddress, NicProtocolTags.LinkDiscovery, (ushort)hdp2Len2);
        var rxHdp2Boot2 = machineB.DequeueRxFrame();

        machineB.Sim.GetTile(0).ResetTileGraph();
        var rebootOut = NativeChipHarness.RunTemplateOnTile0(
            machineB.Sim,
            NativeChipHarness.FindTemplate(container, "DecodeAndIngestHdp2WithRebootCheck"),
            [
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, rxHdp2Boot1.Buffer),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, rxHdp2Boot2.Buffer),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, keyR2IBufB),
                NativeChipHarness.BuildBufferCapArg(machineB.Sim, machineB.BufferCapTag, keyI2RBufB),
            ]);
        Assert.Equal((ushort)0, rebootOut.Left!.AsU16());
        Assert.Equal((ushort)0, rebootOut.Right!.Left!.AsU16());
        Assert.True(rebootOut.Right!.Right!.Left!.AsBool()); // reboot_detected == true!
        Assert.Equal((byte)0, rebootOut.Right!.Right!.Right!.Left!.AsU8()); // Stale session wiped -> StateUnauthenticated (0)!
        Assert.Equal(2UL, rebootOut.Right!.Right!.Right!.Right!.AsU64()); // boot_count updated to 2!
    }

    [Fact]
    public void NativeFlip_ZeroTrust_NatRelay_HopLimit_And_HolePunch_PathPromotion_Over_Partitioned_VirtualSwitch()
    {
        var container = ClusterContainer.Value;
        var vswitch = new VirtualSwitchBackend();
        const ulong hwA = 0x0200_0000_0000_1001UL;
        const ulong hwB = 0x0200_0000_0000_2002UL;
        const ulong hwR = 0x0200_0000_0000_3003UL;

        using var machineA = new NativeFlipMachine(container, hwA, nodeIdSeed: 0xAA11UL, bootCount: 1UL, vswitch, rngSeed: 3001);
        using var machineB = new NativeFlipMachine(container, hwB, nodeIdSeed: 0xBB22UL, bootCount: 1UL, vswitch, rngSeed: 3002);
        using var relayR = new NativeFlipMachine(container, hwR, nodeIdSeed: 0xCC33UL, bootCount: 1UL, vswitch, rngSeed: 3003);

        // Partition direct A <-> B path on VirtualSwitchBackend!
        vswitch.Partition([hwA], [hwB]);
        Assert.True(vswitch.IsPartitioned(hwA, hwB));

        Assert.True(BufferCap.TryReadFrom(relayR.Bus.Send(relayR.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var keyBuf));
        Assert.True(BufferCap.TryReadFrom(relayR.Bus.Send(relayR.CryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var dstIdBuf));
        Assert.True(BufferCap.TryReadFrom(relayR.Bus.Send(relayR.CryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var opaqueBuf));
        var dummyKey = Enumerable.Range(1, 32).Select(static i => (byte)i).ToArray();
        var opaqueCiphertext = Enumerable.Range(10, 48).Select(static i => (byte)i).ToArray();
        Assert.True(relayR.Bus.Buffers.TryWriteComputeBytes(keyBuf, 0, dummyKey, out _));
        Assert.True(relayR.Bus.Buffers.TryWriteComputeBytes(dstIdBuf, 0, machineB.NodeId, out _));
        Assert.True(relayR.Bus.Buffers.TryWriteComputeBytes(opaqueBuf, 0, opaqueCiphertext, out _));

        var relayOut = NativeChipHarness.RunTemplateOnTile0(
            relayR.Sim,
            NativeChipHarness.FindTemplate(container, "ExerciseNatRelayAndHolePunchOnChip"),
            [
                NativeChipHarness.BuildBufferCapArg(relayR.Sim, relayR.BufferCapTag, relayR.TxBuf),
                NativeChipHarness.BuildBufferCapArg(relayR.Sim, relayR.BufferCapTag, opaqueBuf),
                NativeChipHarness.BuildBufferCapArg(relayR.Sim, relayR.BufferCapTag, keyBuf),
                NativeChipHarness.BuildBufferCapArg(relayR.Sim, relayR.BufferCapTag, dstIdBuf),
                relayR.Sim.GetTile(0).AllocateImmU32Node((uint)opaqueCiphertext.Length),
            ]);
        Assert.Equal((ushort)0, relayOut.Left!.AsU16());
        Assert.True(relayOut.Right!.Left!.AsU16() == (ushort)0x8305, $"relayOut={relayOut}");
        Assert.Equal((byte)0, relayOut.Right!.Right!.Left!.AsU8());  // next_hop decremented 1 -> 0!
        Assert.Equal(0x2002UL, relayOut.Right!.Right!.Right!.Left!.AsU64());
        var relayWireLen = relayOut.Right!.Right!.Right!.Right!.Left!.AsU32();
        Assert.True(relayOut.Right!.Right!.Right!.Right!.Right!.AsBool()); // Direct path promotion succeeded!

        // Transmit the encoded RelayForward frame from Relay R -> Machine B across the partitioned switch (R->B is allowed)!
        relayR.TransmitOnNic(hwB, NicProtocolTags.Flip, (ushort)relayWireLen);
        var rxRelayed = machineB.DequeueRxFrame();
        Assert.Equal(hwR, rxRelayed.Header.SrcAddr);
        Assert.Equal(relayWireLen, rxRelayed.Header.PayloadLength);

        // Heal partition so direct A -> B works again!
        vswitch.Heal();
        Assert.False(vswitch.IsPartitioned(hwA, hwB));
    }

    [Fact]
    public void NativeFlip_SecurityNegativeControls_Replay_Unauthenticated_Cleartext_Closed_And_BootRegression()
    {
        var container = ClusterContainer.Value;
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 3_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);

        var outVal = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "ExerciseSecurityNegativeControlsOnChip"),
            []);

        Assert.Equal((ushort)0x8301, outVal.Left!.AsU16());                                      // ErrUnauthenticated before handshake
        Assert.Equal((ushort)0x8301, outVal.Right!.Left!.AsU16());                               // ErrUnauthenticated cleartext SessionData
        Assert.Equal((ushort)0x8302, outVal.Right!.Right!.Left!.AsU16());                        // ErrReplayDetected duplicate seq
        Assert.Equal((ushort)0x8302, outVal.Right!.Right!.Right!.Left!.AsU16());                 // ErrReplayDetected >256 old seq
        Assert.Equal((ushort)0x8309, outVal.Right!.Right!.Right!.Right!.Left!.AsU16());          // ErrBootCountRegression
        Assert.Equal((ushort)0x8301, outVal.Right!.Right!.Right!.Right!.Right!.AsU16());         // ErrUnauthenticated after CloseSession
    }

    [Fact]
    public void NativeFlip_AuditHardening_DirectionalRekey_RouteHijack_RelayBounds_And_ReplayShifts()
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob
            import net/flip_codec as codec
            import net/flip_router as router

            func RunFlipAuditControls
                small_buf : mut io.BufferCap
                rx_buf : mut io.BufferCap
                hjob_buf : mut io.BufferCap
                dig_buf : mut io.BufferCap
            yields (bool, u16, u16, u16, u16, u16)
                let tbl = router.NewFlipPeerTable()
                let nid_a = hjob.MakeHash256(w0 = 0xAA01u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                let nid_b = hjob.MakeHash256(w0 = 0xBB02u64, w1 = 4u64, w2 = 5u64, w3 = 6u64)
                let ba = codec.Hdp2Beacon with node_id = nid_a, boot_count = 1u64, udp_port = 4318u16, capabilities = 3u32, hw_addr = 0x1111u64 end
                let bb = codec.Hdp2Beacon with node_id = nid_b, boot_count = 1u64, udp_port = 4319u16, capabilities = 3u32, hw_addr = 0x2222u64 end
                let (_, pa, _) = tbl.IngestHdp2Beacon(beacon = ba)
                let (_, pb, _) = tbl.IngestHdp2Beacon(beacon = bb)

                // Finding #13a: StateHandshaking MUST reject SessionData (0x8301) AND PromoteDirectPath (0x8301)!
                let _ = tbl.BeginClientHandshake(peer_idx = pa, local_session_id = 100u64)
                let hdr_hs = codec.FlipWireHeader with packet_kind = 4u8, flags = 1u16, hop_limit = 4u8, session_id = 100u64, packet_seq = 1u64, payload_len = 16u16, src_hint_lo = 0u32, src_hint_hi = 0u16 end
                let st_hs_reject = tbl.ValidateInboundSessionHeader(peer_idx = pa, hdr = hdr_hs)
                let st_unauth_promote = tbl.PromoteDirectPath(target_peer_idx = pa, verified_probe_nonce = 12345u64)

                // Finding #1: Identical directional keys (tx_key == rx_key) MUST fail closed with ErrHandshakeFailed (0x8307)!
                let k_tx = hjob.MakeHash256(w0 = 0x11u64, w1 = 0x22u64, w2 = 0x33u64, w3 = 0x44u64)
                let k_rx = hjob.MakeHash256(w0 = 0x55u64, w1 = 0x66u64, w2 = 0x77u64, w3 = 0x88u64)
                let st_same_key = tbl.CompleteClientHandshake(peer_idx = pa, remote_session_id = 200u64, sig_verified = true, tx_key = k_tx, rx_key = k_tx)

                // Establish both peers cleanly with distinct directional keys!
                let st_est_a = tbl.CompleteClientHandshake(peer_idx = pa, remote_session_id = 200u64, sig_verified = true, tx_key = k_tx, rx_key = k_rx)
                let st_est_b = tbl.AcceptClientHello(peer_idx = pb, local_session_id = 300u64, remote_session_id = 400u64, client_boot_count = 1u64, sig_verified = true, tx_key = k_rx, rx_key = k_tx)

                // Finding #2: Spoofed unsigned HDP2 beacon with same boot_count MUST NOT overwrite hw_addr/udp_port of Established peer!
                let spoof = codec.Hdp2Beacon with node_id = nid_a, boot_count = 1u64, udp_port = 9999u16, capabilities = 99u32, hw_addr = 0xDEADu64 end
                let (_, _, _) = tbl.IngestHdp2Beacon(beacon = spoof)
                let route_intact = (tbl.GetPeerHwAddr(peer_idx = pa) == 0x1111u64) and (tbl.GetPeerUdpPort(peer_idx = pa) == 4318u16)

                // Finding #2: Wrong/missing HolePunchProbe nonce MUST reject PromoteDirectPath (0x830A)!
                let _ = tbl.BindRelayPath(target_peer_idx = pa, relay_idx = pb)
                let _ = tbl.InitiateHolePunch(target_peer_idx = pa, punch_nonce = 0xCAFEu64)
                let st_bad_nonce = tbl.PromoteDirectPath(target_peer_idx = pa, verified_probe_nonce = 0xBADu64)

                // Finding #8: Self-loop BindRelayPath & RouteRelayForward + wrong frame_type + empty opaque_len MUST fail!
                let st_self_bind = tbl.BindRelayPath(target_peer_idx = pa, relay_idx = pa)
                let self_env = codec.RelayEnvelope with frame_type = 0x0005u16, target_node_id = nid_a, nonce_or_lease = 1u64, candidate_ipv4 = 0u32, candidate_port = 0u16, hop_limit = 2u8, opaque_len = 16u32 end
                let (st_self_fwd, _, _, _) = tbl.RouteRelayForward(src_peer_idx = pa, env = self_env)
                let bad_type_env = codec.RelayEnvelope with frame_type = 0x0006u16, target_node_id = nid_b, nonce_or_lease = 1u64, candidate_ipv4 = 0u32, candidate_port = 0u16, hop_limit = 2u8, opaque_len = 16u32 end
                let (st_bad_type, _, _, _) = tbl.RouteRelayForward(src_peer_idx = pa, env = bad_type_env)
                let empty_op_env = codec.RelayEnvelope with frame_type = 0x0005u16, target_node_id = nid_b, nonce_or_lease = 1u64, candidate_ipv4 = 0u32, candidate_port = 0u16, hop_limit = 2u8, opaque_len = 0u32 end
                let (st_empty_op, _, _, _) = tbl.RouteRelayForward(src_peer_idx = pa, env = empty_op_env)

                // Finding #10: RecordCausalActorSend returns distinct StatusCausalBuffered (0x8303) vs ErrCausalWindowExceeded (0x830E)!
                let (st_buf_gap, _, _) = tbl.RecordCausalActorSend(peer_idx = pa, causal_seq = 3u64)
                let (st_win_exceed, _, _) = tbl.RecordCausalActorSend(peer_idx = pa, causal_seq = 80u64)

                // Finding #13a: Replay seq==0 rejected (0x8304), multi-word >=64 shift tracks in-window duplicates, >=256 shift drops old seqs!
                let st_seq0 = tbl.PreCheckReplayWindow(peer_idx = pa, packet_seq = 0u64)
                let _ = tbl.CommitReplayWindow(peer_idx = pa, packet_seq = 10u64)
                let _ = tbl.CommitReplayWindow(peer_idx = pa, packet_seq = 80u64) // 70-bit multi-word shift!
                let st_mid_dup = tbl.CommitReplayWindow(peer_idx = pa, packet_seq = 10u64) // still seen in word 1 -> 0x8302!
                let st_mid_ok = tbl.CommitReplayWindow(peer_idx = pa, packet_seq = 11u64)  // unseen in word 1 -> 0!
                let st_mid_dup2 = tbl.CommitReplayWindow(peer_idx = pa, packet_seq = 11u64) // now duplicate -> 0x8302!
                let _ = tbl.CommitReplayWindow(peer_idx = pa, packet_seq = 400u64) // >=256 shift!
                let st_post256 = tbl.CommitReplayWindow(peer_idx = pa, packet_seq = 80u64) // >256 old -> 0x8302!

                // Finding #1: 2^32 rekey limit enforced fail-closed (never wraps ChaCha20 nonce)!
                tbl.tx_packet_seqs[pa] = 0xFFFF_FFFFu64
                let (st_rekey, _, _, _) = tbl.NextOutboundSessionSeq(peer_idx = pa, allocate_causal = false)

                // Finding #7: VerifyAndCommitPushBlock preserves child0 link (missing child -> ErrDanglingChild 0x82C8)!
                let child_missing = hjob.MakeHash256(w0 = 0x9001u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                let parent_claim = hjob.MakeHash256(w0 = 0x9002u64, w1 = 4u64, w2 = 5u64, w3 = 6u64)
                let parent_hdr = hjob.MakeHjobHeader(kind = 3u8, flags = 0u8, child_count = 1u32, payload_len = 16u32, logical_size = 16u64, schema_tag = 1u32)
                let _ = hjob.EncodeHjobHeaderToBuffer(buf = borrow! hjob_buf, offset = 0u32, hdr = parent_hdr)
                let w_c = hjob.WriteHash256ToBuffer(buf = borrow! hjob_buf, offset = 32u32, h = child_missing)
                let w_d = hjob.WriteHash256ToBuffer(buf = borrow! dig_buf, offset = 0u32, h = parent_claim)
                let store = hjob.NewHjobBlockStore()
                var st_push_dangle : u16 = 0u16
                if w_c.BitOr(other = w_d) == 0u64 then
                    let (ps, _) = tbl.VerifyAndCommitPushBlock(peer_idx = pa, claimed_hash = parent_claim, hjob_buf = borrow! hjob_buf, digest_buf = borrow! dig_buf, store = borrow! store)
                    st_push_dangle = ps
                end

                // Finding #9a, #9b, #12c: Bounds guards on BuildChaChaOpenInputFromNicBuffer, PQ extra_key_bytes overflow, & non-zero inner flags!
                let big_hdr = codec.FlipWireHeader with packet_kind = 4u8, flags = 1u16, hop_limit = 4u8, session_id = 100u64, packet_seq = 1u64, payload_len = 500u16, src_hint_lo = 0u32, src_hint_hi = 0u16 end
                let _ = codec.EncodeFlipHeaderToBuffer(buf = borrow! rx_buf, offset = 0u32, hdr = big_hdr)
                let (st_open_oob, _, _) = codec.BuildChaChaOpenInputFromNicBuffer(crypto_in_buf = borrow! small_buf, key = k_rx, nic_rx_buf = borrow! rx_buf, rx_offset = 0u32)
                let pq_f = codec.PqHandshakeFrame with suite_id = 1u16, sig_alg = 3u16, x25519_len = 32u16, mlkem_len = 1184u16, proposed_session_id = 1u64, boot_count = 1u64, timestamp_ticks = 1u64, node_id = nid_a, transcript_hash = nid_b end
                let (st_pq_ovf, _) = codec.EncodePqHandshakeToBuffer(buf = borrow! rx_buf, is_server_hello = false, frame = pq_f, extra_key_bytes = 65500u16)
                let w_fl = rx_buf.StoreU32(offset = 0u32, value = 0x0001_0020u32) // upper 16-bit flags != 0!
                var st_inner_flags : u16 = 0u16
                if w_fl == 0u64 then
                    let (df, _) = codec.DecodeActorSendPlaintextFromBuffer(buf = borrow! rx_buf, offset = 0u32)
                    st_inner_flags = df
                end

                // Finding #13a: CloseSession MUST zeroize BOTH directional keys (GetTxSessionKey.IsZero() && GetRxSessionKey.IsZero())!
                let _ = tbl.CloseSession(peer_idx = pa)
                let keys_zeroed = tbl.GetTxSessionKey(peer_idx = pa).IsZero() and tbl.GetRxSessionKey(peer_idx = pa).IsZero()

                let _ = small_buf.Release()
                let _ = rx_buf.Release()
                let _ = hjob_buf.Release()
                let _ = dig_buf.Release()

                let ok_a = ((st_hs_reject == 0x8301u16) and (st_unauth_promote == 0x8301u16)) and ((st_same_key == 0x8307u16) and ((st_est_a == 0u16) and (st_est_b == 0u16)))
                let ok_b = (route_intact and (st_bad_nonce == 0x830Au16)) and (((st_self_bind == 0x830Au16) and (st_self_fwd == 0x830Au16)) and ((st_bad_type == 0x8304u16) and (st_empty_op == 0x8304u16)))
                let ok_c = ((st_buf_gap == 0x8303u16) and (st_seq0 == 0x8304u16)) and (((st_mid_dup == 0x8302u16) and (st_mid_ok == 0u16)) and ((st_mid_dup2 == 0x8302u16) and (st_post256 == 0x8302u16)))
                let ok_d = ((st_open_oob == 0x8304u16) and (st_pq_ovf == 0x8304u16)) and ((st_inner_flags == 0x830Cu16) and keys_zeroed)
                ret (((ok_a and ok_b) and (ok_c and ok_d)), st_rekey, st_win_exceed, st_push_dangle, st_same_key, st_bad_nonce)
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativeNetworkCatalog.CompileAndLinkWithNetwork(
            driver,
            driverNamespace: "flip_audit_test",
            extraRootTemplates: ["Main", "RunFlipAuditControls", "BufferCap__Release"]);
        var container = linked.Container!;
        var bufCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");
        var sim = new ChipSimulator(container, SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false));
        var bus = new PeripheralBus(sim);
        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var smallBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 256, CapPermissions.Read | CapPermissions.Write, 65536, out var rxBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 256, CapPermissions.Read | CapPermissions.Write, 65536, out var hjobBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var digBuf, out _));

        var outVal = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "RunFlipAuditControls"),
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, smallBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, rxBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, hjobBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, digBuf),
            ]);

        Assert.True(outVal.Left!.AsBool(), $"FlipAudit outVal={outVal}");
        Assert.Equal((ushort)0x830F, outVal.Right!.Left!.AsU16());                    // ErrRekeyRequired at 2^32!
        Assert.Equal((ushort)0x830E, outVal.Right!.Right!.Left!.AsU16());             // ErrCausalWindowExceeded!
        Assert.Equal((ushort)0x82C8, outVal.Right!.Right!.Right!.Left!.AsU16());      // PushBlock child0 preserved -> ErrDanglingChild!
        Assert.Equal((ushort)0x8307, outVal.Right!.Right!.Right!.Right!.Left!.AsU16()); // Identical tx/rx key rejected!
        Assert.Equal((ushort)0x830A, outVal.Right!.Right!.Right!.Right!.Right!.AsU16()); // Bad HolePunch nonce rejected!
    }

    [Fact]
    public void NativeFlip_R813_EndpointObserve_HopLimitDropCounter_And_DirectPromotionPreservesSessionId()
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob
            import net/flip_codec as codec
            import net/flip_router as router

            func RunR813NatControls
                env_buf : mut io.BufferCap
                op_buf : mut io.BufferCap
            yields (bool, u64, u64, u64, u32, u16)
                let tbl = router.NewFlipPeerTable()
                let nid_a = hjob.MakeHash256(w0 = 0xAA13u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                let nid_b = hjob.MakeHash256(w0 = 0xBB13u64, w1 = 4u64, w2 = 5u64, w3 = 6u64)
                let (_, pa, _) = tbl.IngestHdp2Beacon(beacon = codec.Hdp2Beacon with node_id = nid_a, boot_count = 1u64, udp_port = 4318u16, capabilities = 3u32, hw_addr = 0xA130u64 end)
                let (_, pb, _) = tbl.IngestHdp2Beacon(beacon = codec.Hdp2Beacon with node_id = nid_b, boot_count = 1u64, udp_port = 4319u16, capabilities = 3u32, hw_addr = 0xB130u64 end)
                let k1 = hjob.MakeHash256(w0 = 0x101u64, w1 = 2u64, w2 = 3u64, w3 = 4u64)
                let k2 = hjob.MakeHash256(w0 = 0x202u64, w1 = 5u64, w2 = 6u64, w3 = 7u64)
                let _ = tbl.AcceptClientHello(peer_idx = pa, local_session_id = 0x5E55_A001u64, remote_session_id = 0x5E55_A002u64, client_boot_count = 1u64, sig_verified = true, tx_key = k1, rx_key = k2)
                let _ = tbl.AcceptClientHello(peer_idx = pb, local_session_id = 0x5E55_B001u64, remote_session_id = 0x5E55_B002u64, client_boot_count = 1u64, sig_verified = true, tx_key = k2, rx_key = k1)

                // 1. Round-trip InnerEndpointObserve (0x0003) & RecordEndpointObserve.
                let eo = codec.RelayEnvelope with
                    frame_type = codec.InnerEndpointObserve()
                    target_node_id = nid_a
                    nonce_or_lease = 0x1313u64
                    candidate_ipv4 = 0xCB00_712Au32
                    candidate_port = 51234u16
                    hop_limit = 1u8
                    opaque_len = 0u32
                end
                let (e_st, e_len) = codec.EncodeRelayEnvelopeToBuffer(buf = borrow! env_buf, offset = 0u32, env = eo, opaque_src_buf = borrow! op_buf, copy_opaque = false)
                let (d_st, dec_eo) = codec.DecodeRelayEnvelopeFromBuffer(buf = borrow! env_buf, offset = 0u32)
                let rec_st = tbl.RecordEndpointObserve(ipv4 = dec_eo.candidate_ipv4, port = dec_eo.candidate_port)
                let rec_bad_port = tbl.RecordEndpointObserve(ipv4 = dec_eo.candidate_ipv4, port = 0u16)

                // 2. Two hop_limit == 0 RelayForwards MUST drop with 0x8305 and increment hop_limit_drops to 2!
                let zero_fwd = codec.RelayEnvelope with frame_type = codec.InnerRelayForward(), target_node_id = nid_b, nonce_or_lease = 1u64, candidate_ipv4 = 0u32, candidate_port = 0u16, hop_limit = 0u8, opaque_len = 16u32 end
                let (z1, _, _, _) = tbl.RouteRelayForward(src_peer_idx = pa, env = zero_fwd)
                let (z2, _, _, _) = tbl.RouteRelayForward(src_peer_idx = pa, env = zero_fwd)

                // 3. BindRelayPath -> InitiateHolePunch -> PromoteDirectPath MUST increment direct_promotions while preserving session_id!
                let sid_l_before = tbl.local_session_ids[pa]
                let sid_r_before = tbl.remote_session_ids[pa]
                let b_st = tbl.BindRelayPath(target_peer_idx = pa, relay_idx = pb)
                let i_st = tbl.InitiateHolePunch(target_peer_idx = pa, punch_nonce = 0x9988_7766u64)
                let p_st = tbl.PromoteDirectPath(target_peer_idx = pa, verified_probe_nonce = 0x9988_7766u64)
                let sid_preserved = (tbl.local_session_ids[pa] == sid_l_before) and (tbl.remote_session_ids[pa] == sid_r_before)

                let _ = env_buf.Release()
                let _ = op_buf.Release()
                let ok1 = ((e_st == 0u16) and (d_st == 0u16)) and ((e_len == 56u32) and ((rec_st == 0u16) and (rec_bad_port == 0x8304u16)))
                let ok2 = ((z1 == 0x8305u16) and (z2 == 0x8305u16)) and (((b_st == 0u16) and (i_st == 0u16)) and ((p_st == 0u16) and sid_preserved))
                ret (ok1 and ok2, tbl.endpoint_observes, tbl.hop_limit_drops, tbl.direct_promotions, tbl.observed_ipv4, tbl.observed_port)
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativeNetworkCatalog.CompileAndLinkWithNetwork(
            driver,
            driverNamespace: "flip_r813_test",
            extraRootTemplates: ["Main", "RunR813NatControls", "BufferCap__Release"]);
        var container = linked.Container!;
        var bufCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");
        var sim = new ChipSimulator(container, SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false));
        var bus = new PeripheralBus(sim);
        Assert.True(bus.Buffers.TryAllocate(0, 256, CapPermissions.Read | CapPermissions.Write, 65536, out var envBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var opBuf, out _));

        var outVal = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "RunR813NatControls"),
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, envBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, opBuf),
            ]);

        Assert.True(outVal.Left!.AsBool(), $"R813NatControls outVal={outVal}");
        Assert.Equal(1UL, outVal.Right!.Left!.AsU64());                                // endpoint_observes == 1
        Assert.Equal(2UL, outVal.Right!.Right!.Left!.AsU64());                         // hop_limit_drops == 2
        Assert.Equal(1UL, outVal.Right!.Right!.Right!.Left!.AsU64());                  // direct_promotions == 1
        Assert.Equal(0xCB00_712Au, outVal.Right!.Right!.Right!.Right!.Left!.AsU32());  // observed_ipv4 == 203.0.113.42
        Assert.Equal((ushort)51234, outVal.Right!.Right!.Right!.Right!.Right!.AsU16()); // observed_port == 51234
    }

    [Fact]
    public void NativeFlip_R813_AuditDefects1And2_UnknownRelayTarget_OobOffset_And_EncodeRelayBounds_NeverTrap()
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob
            import net/flip_codec as codec
            import net/flip_router as router

            func RunR813AuditDefects1And2
                env_buf : mut io.BufferCap
                small_buf : mut io.BufferCap
                tiny_buf : mut io.BufferCap
                op_src_buf : mut io.BufferCap
            yields (bool, u16, u16, u16, u16, u16)
                let tbl = router.NewFlipPeerTable()
                let nid_a = hjob.MakeHash256(w0 = 0xAA01u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                let nid_unest = hjob.MakeHash256(w0 = 0xBB02u64, w1 = 4u64, w2 = 5u64, w3 = 6u64)
                let nid_unknown = hjob.MakeHash256(w0 = 0xDEAD_BEEFu64, w1 = 9u64, w2 = 8u64, w3 = 7u64)
                let (_, pa, _) = tbl.IngestHdp2Beacon(beacon = codec.Hdp2Beacon with node_id = nid_a, boot_count = 1u64, udp_port = 4318u16, capabilities = 3u32, hw_addr = 0xA001u64 end)
                let (_, _, _) = tbl.IngestHdp2Beacon(beacon = codec.Hdp2Beacon with node_id = nid_unest, boot_count = 1u64, udp_port = 4319u16, capabilities = 3u32, hw_addr = 0xB002u64 end)
                let k1 = hjob.MakeHash256(w0 = 0x1111u64, w1 = 2u64, w2 = 3u64, w3 = 4u64)
                let k2 = hjob.MakeHash256(w0 = 0x2222u64, w1 = 5u64, w2 = 6u64, w3 = 7u64)
                let _ = tbl.AcceptClientHello(peer_idx = pa, local_session_id = 101u64, remote_session_id = 102u64, client_boot_count = 1u64, sig_verified = true, tx_key = k1, rx_key = k2)

                // Defect 1: RouteRelayForward with unknown target_node_id (dst_idx == -1) MUST return ErrPeerNotFound (0x8308) with ZERO chip trap!
                let unknown_env = codec.RelayEnvelope with
                    frame_type = codec.InnerRelayForward()
                    target_node_id = nid_unknown
                    nonce_or_lease = 42u64
                    candidate_ipv4 = 0u32
                    candidate_port = 0u16
                    hop_limit = 2u8
                    opaque_len = 16u32
                end
                let (st_unknown_dst, dst_idx_u, nh_u, hw_u) = tbl.RouteRelayForward(src_peer_idx = pa, env = unknown_env)

                // Also verify known-but-unestablished target returns 0x8308 cleanly!
                let unest_env = codec.RelayEnvelope with
                    frame_type = codec.InnerRelayForward()
                    target_node_id = nid_unest
                    nonce_or_lease = 43u64
                    candidate_ipv4 = 0u32
                    candidate_port = 0u16
                    hop_limit = 2u8
                    opaque_len = 16u32
                end
                let (st_unest_dst, _, _, _) = tbl.RouteRelayForward(src_peer_idx = pa, env = unest_env)

                // Defect 2a: OOB offset passed to decoders MUST NOT trap on USubChecked!
                let (st_dec_relay_oob, _) = codec.DecodeRelayEnvelopeFromBuffer(buf = borrow! env_buf, offset = 999u32)
                let (st_dec_actor_oob, _) = codec.DecodeActorSendPlaintextFromBuffer(buf = borrow! env_buf, offset = 999u32)
                let (st_dec_blk_oob, _) = codec.DecodeBlockTransferFromBuffer(buf = borrow! env_buf, offset = 999u32)

                // Defect 2b: OOB offset / undersized BufferCap on ChaCha seal/assemble/open helpers MUST NOT trap on USubChecked!
                let hdr_ok = codec.FlipWireHeader with packet_kind = 4u8, flags = 1u16, hop_limit = 4u8, session_id = 101u64, packet_seq = 1u64, payload_len = 16u16, src_hint_lo = 0u32, src_hint_hi = 0u16 end
                let hdr_big = codec.FlipWireHeader with packet_kind = 4u8, flags = 1u16, hop_limit = 4u8, session_id = 101u64, packet_seq = 1u64, payload_len = 32u16, src_hint_lo = 0u32, src_hint_hi = 0u16 end
                let (st_seal_oob, _) = codec.BuildChaChaSealInputBuffer(crypto_in_buf = borrow! env_buf, key = k1, hdr = hdr_ok, plaintext_buf = borrow! op_src_buf, pt_offset = 999u32, pt_len = 16u32)
                let (st_seal_small, _) = codec.BuildChaChaSealInputBuffer(crypto_in_buf = borrow! small_buf, key = k1, hdr = hdr_ok, plaintext_buf = borrow! op_src_buf, pt_offset = 0u32, pt_len = 16u32)
                let (st_asm_small, _) = codec.AssembleEncryptedFlipPacketToNicBuffer(nic_tx_buf = borrow! tiny_buf, hdr = hdr_big, crypto_out_buf = borrow! env_buf, ct_and_tag_len = 48u32)
                let (st_open_oob, _, _) = codec.BuildChaChaOpenInputFromNicBuffer(crypto_in_buf = borrow! env_buf, key = k2, nic_rx_buf = borrow! op_src_buf, rx_offset = 999u32)
                let (st_open_small, _, _) = codec.BuildChaChaOpenInputFromNicBuffer(crypto_in_buf = borrow! small_buf, key = k2, nic_rx_buf = borrow! env_buf, rx_offset = 0u32)

                // Defect 2c: EncodeRelayEnvelopeToBuffer bounds & overflow guards (undersized dst, small avail, OOB offset, opaque_src OOB, u32 overflow)!
                let valid_env = codec.RelayEnvelope with
                    frame_type = codec.InnerRelayForward()
                    target_node_id = nid_a
                    nonce_or_lease = 77u64
                    candidate_ipv4 = 0x7F00_0001u32
                    candidate_port = 4318u16
                    hop_limit = 1u8
                    opaque_len = 16u32
                end
                let (st_enc_small_dst, len_small_dst) = codec.EncodeRelayEnvelopeToBuffer(buf = borrow! small_buf, offset = 0u32, env = valid_env, opaque_src_buf = borrow! op_src_buf, copy_opaque = true)
                let (st_enc_small_avail, _) = codec.EncodeRelayEnvelopeToBuffer(buf = borrow! small_buf, offset = 32u32, env = valid_env, opaque_src_buf = borrow! op_src_buf, copy_opaque = false)
                let (st_enc_oob_off, len_oob_off) = codec.EncodeRelayEnvelopeToBuffer(buf = borrow! env_buf, offset = 999u32, env = valid_env, opaque_src_buf = borrow! op_src_buf, copy_opaque = true)
                let big_src_env = codec.RelayEnvelope with
                    frame_type = codec.InnerRelayForward()
                    target_node_id = nid_a
                    nonce_or_lease = 78u64
                    candidate_ipv4 = 0x7F00_0001u32
                    candidate_port = 4318u16
                    hop_limit = 1u8
                    opaque_len = 80u32
                end
                let (st_enc_src_oob, _) = codec.EncodeRelayEnvelopeToBuffer(buf = borrow! env_buf, offset = 0u32, env = big_src_env, opaque_src_buf = borrow! op_src_buf, copy_opaque = true)
                let ovf_env = codec.RelayEnvelope with
                    frame_type = codec.InnerRelayForward()
                    target_node_id = nid_a
                    nonce_or_lease = 79u64
                    candidate_ipv4 = 0x7F00_0001u32
                    candidate_port = 4318u16
                    hop_limit = 1u8
                    opaque_len = 0xFFFF_FFE0u32
                end
                let (st_enc_ovf, _) = codec.EncodeRelayEnvelopeToBuffer(buf = borrow! env_buf, offset = 0u32, env = ovf_env, opaque_src_buf = borrow! op_src_buf, copy_opaque = true)

                let _ = env_buf.Release()
                let _ = small_buf.Release()
                let _ = tiny_buf.Release()
                let _ = op_src_buf.Release()

                let ok_d1 = ((st_unknown_dst == 0x8308u16) and (dst_idx_u == -1)) and (((nh_u == 0u8) and (hw_u == 0u64)) and (st_unest_dst == 0x8308u16))
                let ok_d2a = ((st_dec_relay_oob == 0x8304u16) and (st_dec_actor_oob == 0x8304u16)) and (st_dec_blk_oob == 0x8304u16)
                let ok_d2b = ((st_seal_oob == 0x8304u16) and (st_seal_small == 0x8304u16)) and (((st_asm_small == 0x8304u16) and (st_open_oob == 0x8304u16)) and (st_open_small == 0x8304u16))
                let ok_d2c = (((st_enc_small_dst == 0x8304u16) and (len_small_dst == 0u32)) and (st_enc_small_avail == 0x8304u16)) and (((st_enc_oob_off == 0x8304u16) and (len_oob_off == 0u32)) and ((st_enc_src_oob == 0x8304u16) and (st_enc_ovf == 0x8304u16)))
                ret (((ok_d1 and ok_d2a) and (ok_d2b and ok_d2c)), st_unknown_dst, st_dec_relay_oob, st_enc_small_dst, st_enc_src_oob, st_enc_ovf)
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativeNetworkCatalog.CompileAndLinkWithNetwork(
            driver,
            driverNamespace: "flip_r813_audit12",
            extraRootTemplates: ["Main", "RunR813AuditDefects1And2", "BufferCap__Release"]);
        var container = linked.Container!;
        var bufCapTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");
        var sim = new ChipSimulator(container, SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false));
        var bus = new PeripheralBus(sim);
        Assert.True(bus.Buffers.TryAllocate(0, 256, CapPermissions.Read | CapPermissions.Write, 65536, out var envBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var smallBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var tinyBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var opSrcBuf, out _));

        // Put a valid FlipWireHeader in envBuf[0..32] so BuildChaChaOpenInputFromNicBuffer reaches the small crypto_in_buf check!
        var validWireHdr = new byte[64];
        BinaryPrimitives.WriteUInt16LittleEndian(validWireHdr.AsSpan(0, 2), 0x4648); // "HF"
        validWireHdr[2] = 1; // version
        validWireHdr[3] = 4; // PktSessionData
        BinaryPrimitives.WriteUInt16LittleEndian(validWireHdr.AsSpan(4, 2), 1); // FlagEncrypted
        validWireHdr[6] = 4; // hop_limit
        BinaryPrimitives.WriteUInt64LittleEndian(validWireHdr.AsSpan(8, 8), 101UL);
        BinaryPrimitives.WriteUInt64LittleEndian(validWireHdr.AsSpan(16, 8), 1UL);
        BinaryPrimitives.WriteUInt16LittleEndian(validWireHdr.AsSpan(24, 2), 16); // payload_len = 16
        Assert.True(bus.Buffers.TryWriteComputeBytes(envBuf, 0, validWireHdr, out _));

        var outVal = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "RunR813AuditDefects1And2"),
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, envBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, smallBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, tinyBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufCapTag, opSrcBuf),
            ]);

        Assert.True(outVal.Left!.AsBool(), $"R813AuditDefects1And2 outVal={outVal}");
        Assert.Equal((ushort)0x8308, outVal.Right!.Left!.AsU16());                                // Unknown RelayForward dst_idx == -1 -> 0x8308 (no trap!)
        Assert.Equal((ushort)0x8304, outVal.Right!.Right!.Left!.AsU16());                         // DecodeRelayEnvelopeFromBuffer OOB offset -> 0x8304 (no trap!)
        Assert.Equal((ushort)0x8304, outVal.Right!.Right!.Right!.Left!.AsU16());                  // EncodeRelayEnvelopeToBuffer undersized dst -> 0x8304
        Assert.Equal((ushort)0x8304, outVal.Right!.Right!.Right!.Right!.Left!.AsU16());           // EncodeRelayEnvelopeToBuffer opaque_src OOB -> 0x8304
        Assert.Equal((ushort)0x8304, outVal.Right!.Right!.Right!.Right!.Right!.AsU16());          // EncodeRelayEnvelopeToBuffer u32 overflow -> 0x8304
    }
}
