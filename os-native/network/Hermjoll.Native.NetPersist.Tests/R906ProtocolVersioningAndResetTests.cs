using System.Buffers.Binary;
using System.Text;
using Hermjoll.Native.Network;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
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
/// On-chip <see cref="ChipSimulator"/> + live <see cref="CryptoEdgeActor"/> verification suite for milestone
/// <b>R9-06</b> (<c>SPEC-GOV-PROTOCOL-RESET</c>, Accepted — Option A):
/// <list type="number">
///   <item>72-byte <c>"HDP3"</c> discovery beacon codec &amp; fail-closed CRC/flags/epoch/version negative controls.</item>
///   <item>Anti-downgrade <c>[min_proto_ver, max_proto_ver]</c> negotiation, cross-<c>NetworkId</c> / cross-<c>NetworkEpoch</c>
///     quarantine, MITM downgrade transcript detection (<c>0x8544</c>), and anti-amplification <c>PktVersionAdvisory (0x08)</c>
///     + per-peer rate limiter.</item>
///   <item>Real <c>3-of-5</c> Steward <c>"HESN"</c> v1 <c>EpochSunsetNotice</c> verification over ephemeral Ed25519 keys
///     and live <see cref="CryptoEdgeActor"/> (ZERO hardcoded private keys!), plus all forgery/tamper negative controls.</item>
///   <item><c>"HLAR"</c> v1 Selective Local Archive export/import verifying clean local user documents/notes/code survive
///     <c>Epoch 1 -&gt; Epoch 2</c> while balances, remote caches, old keys, and <c>SignedRoot</c> credentials are quarantined.</item>
/// </list>
/// </summary>
public sealed class R906ProtocolVersioningAndResetTests
{
    private static SecureRandom CreateDeterministicRng(long seed)
    {
        var gen = new DigestRandomGenerator(new Sha256Digest());
        gen.AddSeedMaterial(seed);
        return new SecureRandom(gen);
    }

    private static readonly Lazy<LaeradrContainer> GovContainer = new(() =>
    {
        const string driver = """
            import std/io as io
            import persist/hjob_store as hjob
            import net/flip_codec as codec
            import net/flip_router as router
            import net/governance_epoch as gov

            func ProbeCryptoEd25519OnChip
                crypto_cap : io.DeviceCap
            yields u32
                if gov.ProbeCryptoEd25519Capability(crypto_cap = crypto_cap) then
                    ret 1u32
                end
                ret 0u32
            end

            func EncodeHdp3OnChip
                buf : mut io.BufferCap
                min_ver : u16
                max_ver : u16
                net_id : u32
                net_epoch : u32
                boot_count : u64
                udp_port : u16
                flags : u16
                hw_addr : u64
            yields u32
                let b = codec.Hdp3Beacon with
                    min_proto_ver = min_ver
                    max_proto_ver = max_ver
                    network_id = net_id
                    network_epoch = net_epoch
                    node_id = hjob.MakeHash256(w0 = 0x1122_3344_5566_7788u64, w1 = 0x99AA_BBCC_DDEE_FF01u64, w2 = 0x1020_3040_5060_7080u64, w3 = 0xA1B2_C3D4_E5F6_0718u64)
                    boot_count = boot_count
                    udp_port = udp_port
                    flags = flags
                    hw_addr = hw_addr
                end
                let len = codec.EncodeHdp3BeaconToBuffer(buf = borrow! buf, offset = 0u32, beacon = b)
                let _ = buf.Release()
                ret len
            end

            func DecodeHdp3OnChip
                buf : mut io.BufferCap
            yields (u16, u32, u32, u16, u16, u16)
                let (st, b) = codec.DecodeHdp3BeaconFromBuffer(buf = borrow! buf, offset = 0u32)
                let _ = buf.Release()
                ret (st, b.network_id, b.network_epoch, b.min_proto_ver, b.max_proto_ver, b.flags)
            end

            func NegotiateVersionOnChip
                init_net : u32
                init_ep : u32
                init_min : u16
                init_max : u16
                local_net : u32
                local_ep : u32
                local_min : u16
                local_max : u16
            yields (u16, u8)
                ret codec.NegotiateProtocolVersion(
                    init_net_id = init_net,
                    init_epoch = init_ep,
                    init_min = init_min,
                    init_max = init_max,
                    local_net_id = local_net,
                    local_epoch = local_ep,
                    local_min = local_min,
                    local_max = local_max)
            end

            func StageTranscriptOnChip
                buf : mut io.BufferCap
                chosen_ver : u8
                net_id : u32
                net_epoch : u32
                init_min : u16
                init_max : u16
                local_min : u16
                local_max : u16
                suites_mask : u32
            yields (u16, u32)
                let n_init = hjob.MakeHash256(w0 = 0xAA01u64, w1 = 0xAA02u64, w2 = 0xAA03u64, w3 = 0xAA04u64)
                let n_resp = hjob.MakeHash256(w0 = 0xBB01u64, w1 = 0xBB02u64, w2 = 0xBB03u64, w3 = 0xBB04u64)
                let (st, len) = codec.StageEpochHandshakeTranscript(
                    buf = borrow! buf,
                    offset = 0u32,
                    chosen_ver = chosen_ver,
                    network_id = net_id,
                    network_epoch = net_epoch,
                    init_min = init_min,
                    init_max = init_max,
                    local_min = local_min,
                    local_max = local_max,
                    offered_suites_mask = suites_mask,
                    init_node_id = n_init,
                    resp_node_id = n_resp)
                let _ = buf.Release()
                ret (st, len)
            end

            func VerifyTranscriptDigestOnChip
                expected_buf : mut io.BufferCap
                actual_buf : mut io.BufferCap
            yields u16
                let exp_h = hjob.ReadHash256FromBuffer(buf = borrow! expected_buf, offset = 0u32)
                let st = codec.VerifyEpochHandshakeTranscriptDigest(
                    expected_digest = exp_h,
                    actual_digest_buf = borrow! actual_buf,
                    digest_offset = 0u32)
                let _ = expected_buf.Release()
                let _ = actual_buf.Release()
                ret st
            end

            func TestRouterEpochQuarantineAndAdvisoryRateLimitOnChip
                adv_buf : mut io.BufferCap
            yields (u16, u16, u16, u16, u32, u32, u32, u32)
                let tbl = router.NewFlipPeerTable()
                let st_cfg = tbl.ConfigureNetworkDomain(
                    network_id = codec.NetworkIdMainnet(),
                    network_epoch = 2u32,
                    min_ver = 1u16,
                    max_ver = 2u16)
                let _ = tbl.SetAdvisoryMinIntervalTicks(min_interval_ticks = 1000u64)

                // 1. Cross-epoch peer (Epoch 1 vs local Epoch 2) -> ErrNetworkEpochMismatch (0x8542), never inserted!
                let b_e1 = codec.Hdp3Beacon with
                    min_proto_ver = 1u16
                    max_proto_ver = 2u16
                    network_id = codec.NetworkIdMainnet()
                    network_epoch = 1u32
                    node_id = hjob.MakeHash256(w0 = 0xE1u64, w1 = 1u64, w2 = 0u64, w3 = 0u64)
                    boot_count = 1u64
                    udp_port = 4318u16
                    flags = 0u16
                    hw_addr = 0x0200_0000_0001u64
                end
                let (st_e1, _, _, _) = tbl.IngestHdp3Beacon(beacon = b_e1)

                // 2. Cross-network peer (Testnet vs Mainnet) -> ErrNetworkIdMismatch (0x8541), never inserted!
                let b_net = codec.Hdp3Beacon with
                    min_proto_ver = 1u16
                    max_proto_ver = 2u16
                    network_id = codec.NetworkIdTestnet()
                    network_epoch = 2u32
                    node_id = hjob.MakeHash256(w0 = 0xE2u64, w1 = 2u64, w2 = 0u64, w3 = 0u64)
                    boot_count = 1u64
                    udp_port = 4318u16
                    flags = 0u16
                    hw_addr = 0x0200_0000_0002u64
                end
                let (st_net, _, _, _) = tbl.IngestHdp3Beacon(beacon = b_net)

                // 3. Disjoint version peer (v3..v4 vs v1..v2) -> ErrProtocolVersionUnsupported (0x8543), never inserted!
                let b_ver = codec.Hdp3Beacon with
                    min_proto_ver = 3u16
                    max_proto_ver = 4u16
                    network_id = codec.NetworkIdMainnet()
                    network_epoch = 2u32
                    node_id = hjob.MakeHash256(w0 = 0xE3u64, w1 = 3u64, w2 = 0u64, w3 = 0u64)
                    boot_count = 1u64
                    udp_port = 4318u16
                    flags = 0u16
                    hw_addr = 0x0200_0000_0003u64
                end
                let (st_ver, _, _, _) = tbl.IngestHdp3Beacon(beacon = b_ver)

                // 4. Matching (HMJ1, Epoch 2, v1..v2) succeeds with chosen_ver = 2!
                let b_ok = codec.Hdp3Beacon with
                    min_proto_ver = 1u16
                    max_proto_ver = 2u16
                    network_id = codec.NetworkIdMainnet()
                    network_epoch = 2u32
                    node_id = hjob.MakeHash256(w0 = 0xE4u64, w1 = 4u64, w2 = 0u64, w3 = 0u64)
                    boot_count = 1u64
                    udp_port = 4318u16
                    flags = 1u16
                    hw_addr = 0x0200_0000_0004u64
                end
                let (st_ok, pidx, _, chosen) = tbl.IngestHdp3Beacon(beacon = b_ok)

                // 5. Advisory rate limiter: t=5000 allowed, t=5500 suppressed, t=4999 (regression) suppressed, t=6000 allowed!
                let r0 = tbl.CanEmitVersionAdvisory(peer_hw = 0x0200_0000_0001u64, now_ticks = 5000u64)
                let r1 = tbl.CanEmitVersionAdvisory(peer_hw = 0x0200_0000_0001u64, now_ticks = 5500u64)
                let r2 = tbl.CanEmitVersionAdvisory(peer_hw = 0x0200_0000_0001u64, now_ticks = 4999u64)
                let r3 = tbl.CanEmitVersionAdvisory(peer_hw = 0x0200_0000_0001u64, now_ticks = 6000u64)
                var rate_bits : u32 = 0u32
                if r0 then rate_bits = rate_bits.BitOr(other = 1u32) end
                if r1 then rate_bits = rate_bits.BitOr(other = 2u32) end
                if r2 then rate_bits = rate_bits.BitOr(other = 4u32) end
                if r3 then rate_bits = rate_bits.BitOr(other = 8u32) end

                // 6. Encode 88B PktVersionAdvisory wire frame (< 128B HandshakeInit) & round-trip payload!
                let adv = codec.VersionAdvisoryPacket with
                    responder_network_id = codec.NetworkIdMainnet()
                    responder_network_epoch = 2u32
                    responder_min_ver = 1u16
                    responder_max_ver = 2u16
                    reason_code = codec.ErrNetworkEpochMismatch()
                    flags = codec.Hdp3FlagHasSunsetNotice()
                    sunset_notice_hash = hjob.MakeHash256(w0 = 0xCAFEu64, w1 = 0xBABEu64, w2 = 1u64, w3 = 2u64)
                end
                let (w_st, wire_len) = codec.EncodeVersionAdvisoryWireFrameToBuffer(
                    buf = borrow! adv_buf,
                    adv = adv,
                    src_hint_lo = 0x1122u32,
                    src_hint_hi = 0x3344u16)
                let (d_st, dec_adv) = codec.DecodeVersionAdvisoryFromBuffer(buf = borrow! adv_buf, offset = 32u32)
                var ok_flags : u32 = 0u32
                if ((st_cfg == 0u16) and (w_st == 0u16)) and ((d_st == 0u16) and ((dec_adv.responder_network_epoch == 2u32) and (tbl.GetNegotiatedVersion(peer_idx = pidx) == chosen))) then
                    ok_flags = 1u32
                end
                let _ = adv_buf.Release()
                ret (st_e1, st_net, st_ver, st_ok, tbl.PeerCount(), wire_len, rate_bits, ok_flags)
            end

            func EncodeHesnBodyOnChip
                hesn_buf : mut io.BufferCap
                reason_buf : mut io.BufferCap
                severity : u8
                policy : u8
                sig_count : u8
                net_id : u32
                old_ep : u32
                new_ep : u32
                reason_len : u16
            yields (u16, u32)
                let notice = gov.EpochSunsetNotice with
                    version = 1u8
                    severity = severity
                    migration_policy = policy
                    sig_count = sig_count
                    network_id = net_id
                    old_epoch = old_ep
                    new_epoch = new_ep
                    issued_jd_ticks = 2_461_400_000_000u64
                    sunset_jd_ticks = 2_461_430_000_000u64
                    min_new_hnbi_boot_epoch = 42u64
                    reason_len = reason_len
                    canonical_body_len = 0u32
                    steward_mask = 0u8
                end
                let (st, blen) = gov.EncodeHesnBodyToBuffer(
                    buf = borrow! hesn_buf,
                    offset = 0u32,
                    notice = notice,
                    reason_buf = borrow! reason_buf,
                    reason_offset = 0u32)
                let _ = hesn_buf.Release()
                let _ = reason_buf.Release()
                ret (st, blen)
            end

            func StageHesnMessageOnChip
                hesn_buf : mut io.BufferCap
                body_len : u32
                msg_buf : mut io.BufferCap
            yields (u16, u32)
                let (st, mlen) = gov.StageHesnSigningMessage(
                    hesn_buf = borrow! hesn_buf,
                    hesn_offset = 0u32,
                    body_len = body_len,
                    msg_out_buf = borrow! msg_buf,
                    out_offset = 0u32)
                let _ = hesn_buf.Release()
                let _ = msg_buf.Release()
                ret (st, mlen)
            end

            func AppendHesnSigOnChip
                hesn_buf : mut io.BufferCap
                offset : u32
                steward_idx : u8
                sig_buf : mut io.BufferCap
            yields u16
                let st = gov.AppendHesnSignatureEntry(
                    buf = borrow! hesn_buf,
                    offset = offset,
                    steward_index = steward_idx,
                    sig_alg = codec.SigAlgEd25519(),
                    sig_buf = borrow! sig_buf,
                    sig_offset = 0u32)
                let _ = hesn_buf.Release()
                let _ = sig_buf.Release()
                ret st
            end

            func StageHesnVerifySlotOnChip
                hesn_buf : mut io.BufferCap
                hesn_len : u32
                pubkeys_buf : mut io.BufferCap
                slot_idx : u8
                crypto_in_buf : mut io.BufferCap
            yields (u16, u32, u8)
                let (st, in_len, s_idx) = gov.StageHesnEd25519VerifyInput(
                    hesn_buf = borrow! hesn_buf,
                    hesn_offset = 0u32,
                    hesn_len = hesn_len,
                    steward_pubkeys_dma = borrow! pubkeys_buf,
                    pubkeys_offset = 0u32,
                    sig_slot_idx = slot_idx,
                    crypto_in_buf = borrow! crypto_in_buf,
                    out_offset = 0u32)
                let _ = hesn_buf.Release()
                let _ = pubkeys_buf.Release()
                let _ = crypto_in_buf.Release()
                ret (st, in_len, s_idx)
            end

            func FinalizeHesnQuorumOnChip
                hesn_buf : mut io.BufferCap
                hesn_len : u32
                expected_net_id : u32
                expected_old_ep : u32
                results_buf : mut io.BufferCap
            yields (u16, u32, u8, u8)
                let (st, notice) = gov.VerifyHesnQuorumResults(
                    hesn_buf = borrow! hesn_buf,
                    hesn_offset = 0u32,
                    hesn_len = hesn_len,
                    expected_network_id = expected_net_id,
                    expected_old_epoch = expected_old_ep,
                    verify_results_dma = borrow! results_buf,
                    results_offset = 0u32)
                let _ = hesn_buf.Release()
                let _ = results_buf.Release()
                ret (st, notice.new_epoch, notice.steward_mask, notice.migration_policy)
            end

            func ExportCleanArchiveOnChip
                buf : mut io.BufferCap
                policy : u8
            yields (u16, u32)
                let hdr = gov.LocalArchiveHeader with
                    network_id = codec.NetworkIdMainnet()
                    source_epoch = 1u32
                    target_epoch = 2u32
                    exported_jd_ticks = 2_461_401_000_000u64
                    entry_count = 3u16
                end
                let s0 = gov.BeginLocalArchiveExport(buf = borrow! buf, offset = 0u32, hdr = hdr, migration_policy = policy)
                if s0 != 0u16 then
                    let _ = buf.Release()
                    ret (s0, 0u32)
                end
                let e0 = gov.LocalArchiveEntry with
                    content_hash = hjob.MakeHash256(w0 = 0xD0C1u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                    hjob_kind = hjob.KindRawLeaf()
                    entry_class = gov.ArchiveClassLocalDocument()
                    entry_flags = 0u16
                    byte_len = 4096u32
                end
                let e1 = gov.LocalArchiveEntry with
                    content_hash = hjob.MakeHash256(w0 = 0xD0C2u64, w1 = 4u64, w2 = 5u64, w3 = 6u64)
                    hjob_kind = hjob.KindStructNode()
                    entry_class = gov.ArchiveClassLocalNote()
                    entry_flags = 0u16
                    byte_len = 1024u32
                end
                let e2 = gov.LocalArchiveEntry with
                    content_hash = hjob.MakeHash256(w0 = 0xD0C3u64, w1 = 7u64, w2 = 8u64, w3 = 9u64)
                    hjob_kind = hjob.KindCodeBundle()
                    entry_class = gov.ArchiveClassVerdandiCode()
                    entry_flags = 0u16
                    byte_len = 8192u32
                end
                let s1 = gov.WriteLocalArchiveEntry(buf = borrow! buf, archive_offset = 0u32, entry_idx = 0u16, entry = e0)
                let s2 = gov.WriteLocalArchiveEntry(buf = borrow! buf, archive_offset = 0u32, entry_idx = 1u16, entry = e1)
                let s3 = gov.WriteLocalArchiveEntry(buf = borrow! buf, archive_offset = 0u32, entry_idx = 2u16, entry = e2)
                if ((s1 != 0u16) or (s2 != 0u16)) or (s3 != 0u16) then
                    let _ = buf.Release()
                    ret (0x8546u16, 0u32)
                end
                let (sf, total_len) = gov.FinalizeLocalArchiveExport(buf = borrow! buf, archive_offset = 0u32, entry_count = 3u16)
                let _ = buf.Release()
                ret (sf, total_len)
            end

            func ValidateToxicArchiveEntryOnChip
                hjob_kind : u8
                entry_class : u8
                entry_flags : u16
            yields u16
                let e = gov.LocalArchiveEntry with
                    content_hash = hjob.MakeHash256(w0 = 0xBAD1u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                    hjob_kind = hjob_kind
                    entry_class = entry_class
                    entry_flags = entry_flags
                    byte_len = 512u32
                end
                ret gov.ValidateArchiveEntry(entry = e)
            end

            func ImportArchiveOnChip
                buf : mut io.BufferCap
                total_len : u32
                target_net_id : u32
                target_epoch : u32
                policy : u8
            yields (u16, u16, u64)
                let (st, hdr, imported_bytes) = gov.ValidateAndImportLocalArchive(
                    buf = borrow! buf,
                    archive_offset = 0u32,
                    total_len = total_len,
                    target_network_id = target_net_id,
                    target_epoch = target_epoch,
                    migration_policy = policy)
                let _ = buf.Release()
                ret (st, hdr.entry_count, imported_bytes)
            end

            func RecomputeArchiveCrcOnChip
                buf : mut io.BufferCap
                entry_count : u16
            yields (u16, u32)
                let (st, total_len) = gov.FinalizeLocalArchiveExport(buf = borrow! buf, archive_offset = 0u32, entry_count = entry_count)
                let _ = buf.Release()
                ret (st, total_len)
            end

            // Finding 1 regression: exercises ALL 12 previously eager-or bounds checks with offset > buf.byte_length
            // AND archive_offset = 0xFFFF_FFF0u32! Every single call MUST return clean error codes (zero hardware Err(Overflow)!).
            func TestBoundsOverflowResistanceOnChip
                buf : mut io.BufferCap
                aux_buf : mut io.BufferCap
                hesn_buf : mut io.BufferCap
                hesn_len : u32
            yields (u16, u16, u16, u16, u16, u16, u16, u16, u16, u16, u16, u16)
                let oob : u32 = 1056u32
                let aux_oob : u32 = 288u32
                let hi_off : u32 = 0xFFFF_FFF0u32

                // 1 & 2: AppendHesnSignatureEntry (offset > byte_length AND sig_offset > sig_buf.byte_length)
                let s1 = gov.AppendHesnSignatureEntry(buf = borrow! buf, offset = oob, steward_index = 0u8, sig_alg = 1u16, sig_buf = borrow! aux_buf, sig_offset = 0u32)
                let s2 = gov.AppendHesnSignatureEntry(buf = borrow! buf, offset = 0u32, steward_index = 0u8, sig_alg = 1u16, sig_buf = borrow! aux_buf, sig_offset = aux_oob)

                // 3 & 4: StageHesnSigningMessage (hesn_offset > byte_length AND out_offset > byte_length)
                let (s3, _) = gov.StageHesnSigningMessage(hesn_buf = borrow! buf, hesn_offset = oob, body_len = 46u32, msg_out_buf = borrow! aux_buf, out_offset = 0u32)
                let (s4, _) = gov.StageHesnSigningMessage(hesn_buf = borrow! buf, hesn_offset = 0u32, body_len = 46u32, msg_out_buf = borrow! aux_buf, out_offset = aux_oob)

                // 5 & 6: StageHesnEd25519VerifyInput (pubkeys_offset > byte_length AND out_offset > byte_length)
                let (s5, _, _) = gov.StageHesnEd25519VerifyInput(hesn_buf = borrow! hesn_buf, hesn_offset = 0u32, hesn_len = hesn_len, steward_pubkeys_dma = borrow! aux_buf, pubkeys_offset = aux_oob, sig_slot_idx = 0u8, crypto_in_buf = borrow! buf, out_offset = 0u32)
                let (s6, _, _) = gov.StageHesnEd25519VerifyInput(hesn_buf = borrow! hesn_buf, hesn_offset = 0u32, hesn_len = hesn_len, steward_pubkeys_dma = borrow! aux_buf, pubkeys_offset = 0u32, sig_slot_idx = 0u8, crypto_in_buf = borrow! buf, out_offset = oob)

                // 7: VerifyHesnQuorumResults (results_offset > verify_results_dma.byte_length)
                let (s7, _) = gov.VerifyHesnQuorumResults(hesn_buf = borrow! hesn_buf, hesn_offset = 0u32, hesn_len = hesn_len, expected_network_id = codec.NetworkIdMainnet(), expected_old_epoch = 1u32, verify_results_dma = borrow! aux_buf, results_offset = aux_oob)

                // 8: BeginLocalArchiveExport (offset > byte_length)
                let ahdr = gov.LocalArchiveHeader with network_id = codec.NetworkIdMainnet(), source_epoch = 1u32, target_epoch = 2u32, exported_jd_ticks = 100u64, entry_count = 1u16 end
                let s8 = gov.BeginLocalArchiveExport(buf = borrow! buf, offset = oob, hdr = ahdr, migration_policy = 2u8)

                // 9 & 10: WriteLocalArchiveEntry & ReadLocalArchiveEntry with archive_offset = 0xFFFF_FFF0u32 (no u32 add overflow!)
                let aent = gov.LocalArchiveEntry with content_hash = hjob.MakeHash256(w0 = 1u64, w1 = 2u64, w2 = 3u64, w3 = 4u64), hjob_kind = 1u8, entry_class = 1u8, entry_flags = 0u16, byte_len = 64u32 end
                let s9 = gov.WriteLocalArchiveEntry(buf = borrow! buf, archive_offset = hi_off, entry_idx = 0u16, entry = aent)
                let (s10, _) = gov.ReadLocalArchiveEntry(buf = borrow! buf, archive_offset = hi_off, entry_idx = 0u16)

                // 11 & 12: FinalizeLocalArchiveExport & ValidateAndImportLocalArchive (archive_offset > byte_length)
                let (s11, _) = gov.FinalizeLocalArchiveExport(buf = borrow! buf, archive_offset = oob, entry_count = 1u16)
                let (s12, _, _) = gov.ValidateAndImportLocalArchive(buf = borrow! buf, archive_offset = oob, total_len = 84u32, target_network_id = codec.NetworkIdMainnet(), target_epoch = 2u32, migration_policy = 2u8)

                let _ = buf.Release()
                let _ = aux_buf.Release()
                let _ = hesn_buf.Release()
                ret (s1, s2, s3, s4, s5, s6, s7, s8, s9, s10, s11, s12)
            end

            // Findings 3 & 5 regression:
            //   - 17-source rotation on CanEmitVersionAdvisory fails closed without evicting active slots, then reclaims after interval!
            //   - Unsigned HDP3 beacon claiming max_proto_ver=1 CANNOT overwrite peer_negotiated_ver=2 on Established peer!
            //   - Client-initiator path (IngestHdp3Beacon -> BeginClientHandshake -> CompleteClientHandshake) preserves negotiated ver=2
            //     and resists spoofed unsigned v1..v1 HDP3 beacons!
            //   - CloseSession AND reboot reset peer_negotiated_ver back to 0!
            func TestRouterAuditFixesOnChip yields (u32, u8, u8, u8, u8, u8, u8)
                let tbl = router.NewFlipPeerTable()
                let _ = tbl.ConfigureNetworkDomain(network_id = codec.NetworkIdMainnet(), network_epoch = 2u32, min_ver = 1u16, max_ver = 2u16)
                let _ = tbl.SetAdvisoryMinIntervalTicks(min_interval_ticks = 1000u64)

                // 1. Finding 3: Fill all 16 slots at t=1000 -> all 16 allowed; 17th source fails closed; replaying source #0 fails closed;
                //    after t=2000, expired slot is cleanly reclaimed!
                var ok_bits : u32 = 0u32
                var emitted_first16 : u32 = 0u32
                var k : u64 = 1u64
                while k <= 16u64 do
                    if tbl.CanEmitVersionAdvisory(peer_hw = 0x1000u64.AddWrap(other = k), now_ticks = 1000u64) then
                        emitted_first16 = emitted_first16 + 1u32
                    end
                    k = k + 1u64
                end
                if emitted_first16 == 16u32 then ok_bits = ok_bits.BitOr(other = 1u32) end
                if not tbl.CanEmitVersionAdvisory(peer_hw = 0x1011u64, now_ticks = 1000u64) then ok_bits = ok_bits.BitOr(other = 2u32) end
                if not tbl.CanEmitVersionAdvisory(peer_hw = 0x1001u64, now_ticks = 1000u64) then ok_bits = ok_bits.BitOr(other = 4u32) end
                if tbl.CanEmitVersionAdvisory(peer_hw = 0x1011u64, now_ticks = 2000u64) then ok_bits = ok_bits.BitOr(other = 8u32) end

                // 2. Finding 5 (Responder path): Ingest HDP3 (v1..v2 -> ver=2), establish session, then spoof unsigned HDP3 (v1..v1) with same boot_count=1 -> ver MUST stay 2!
                let nid = hjob.MakeHash256(w0 = 0x5555u64, w1 = 1u64, w2 = 2u64, w3 = 3u64)
                let b_v2 = codec.Hdp3Beacon with
                    min_proto_ver = 1u16
                    max_proto_ver = 2u16
                    network_id = codec.NetworkIdMainnet()
                    network_epoch = 2u32
                    node_id = nid
                    boot_count = 1u64
                    udp_port = 4318u16
                    flags = 0u16
                    hw_addr = 0x0200_0000_0055u64
                end
                let (_, pidx, _, _) = tbl.IngestHdp3Beacon(beacon = b_v2)
                let txk = hjob.MakeHash256(w0 = 11u64, w1 = 22u64, w2 = 33u64, w3 = 44u64)
                let rxk = hjob.MakeHash256(w0 = 55u64, w1 = 66u64, w2 = 77u64, w3 = 88u64)
                let _ = tbl.AcceptClientHello(peer_idx = pidx, local_session_id = 101u64, remote_session_id = 202u64, client_boot_count = 1u64, sig_verified = true, tx_key = txk, rx_key = rxk)

                let b_spoof_v1 = codec.Hdp3Beacon with
                    min_proto_ver = 1u16
                    max_proto_ver = 1u16
                    network_id = codec.NetworkIdMainnet()
                    network_epoch = 2u32
                    node_id = nid
                    boot_count = 1u64
                    udp_port = 4318u16
                    flags = 0u16
                    hw_addr = 0x0200_0000_0099u64
                end
                let (_, _, _, ret_ver_during_est) = tbl.IngestHdp3Beacon(beacon = b_spoof_v1)
                let ver_after_spoof = tbl.GetNegotiatedVersion(peer_idx = pidx)

                // CloseSession resets peer_negotiated_ver to 0!
                let _ = tbl.CloseSession(peer_idx = pidx)
                let ver_after_close = tbl.GetNegotiatedVersion(peer_idx = pidx)

                // Re-establish on v2, then trigger reboot via HDP2 boot_count=2 -> peer_negotiated_ver resets to 0!
                let (_, _, _, _) = tbl.IngestHdp3Beacon(beacon = b_v2)
                let _ = tbl.AcceptClientHello(peer_idx = pidx, local_session_id = 103u64, remote_session_id = 204u64, client_boot_count = 1u64, sig_verified = true, tx_key = txk, rx_key = rxk)
                let b_reboot = codec.Hdp2Beacon with node_id = nid, boot_count = 2u64, udp_port = 4318u16, capabilities = 0u32, hw_addr = 0x0200_0000_0055u64 end
                let (_, _, _) = tbl.IngestHdp2Beacon(beacon = b_reboot)
                let ver_after_reboot = tbl.GetNegotiatedVersion(peer_idx = pidx)

                // 3. Pass-2 Finding (Client-initiator path): IngestHdp3Beacon -> BeginClientHandshake -> CompleteClientHandshake
                //    MUST preserve peer_negotiated_ver == 2 AND stay 2 after spoofed unsigned v1..v1 HDP3!
                let cid = hjob.MakeHash256(w0 = 0x7777u64, w1 = 9u64, w2 = 8u64, w3 = 7u64)
                let c_v2 = codec.Hdp3Beacon with
                    min_proto_ver = 1u16
                    max_proto_ver = 2u16
                    network_id = codec.NetworkIdMainnet()
                    network_epoch = 2u32
                    node_id = cid
                    boot_count = 1u64
                    udp_port = 4318u16
                    flags = 0u16
                    hw_addr = 0x0200_0000_0077u64
                end
                let (_, cidx, _, _) = tbl.IngestHdp3Beacon(beacon = c_v2)
                let _ = tbl.BeginClientHandshake(peer_idx = cidx, local_session_id = 301u64)
                let _ = tbl.CompleteClientHandshake(peer_idx = cidx, remote_session_id = 402u64, sig_verified = true, tx_key = txk, rx_key = rxk)
                let client_ver_after_est = tbl.GetNegotiatedVersion(peer_idx = cidx)
                let c_spoof_v1 = codec.Hdp3Beacon with
                    min_proto_ver = 1u16
                    max_proto_ver = 1u16
                    network_id = codec.NetworkIdMainnet()
                    network_epoch = 2u32
                    node_id = cid
                    boot_count = 1u64
                    udp_port = 4318u16
                    flags = 0u16
                    hw_addr = 0x0200_0000_0088u64
                end
                let (_, _, _, _) = tbl.IngestHdp3Beacon(beacon = c_spoof_v1)
                let client_ver_after_spoof = tbl.GetNegotiatedVersion(peer_idx = cidx)

                ret (ok_bits, ret_ver_during_est, ver_after_spoof, ver_after_close, ver_after_reboot, client_ver_after_est, client_ver_after_spoof)
            end

            func DecodeVersionAdvisoryOnChip
                buf : mut io.BufferCap
            yields u16
                let (st, _) = codec.DecodeVersionAdvisoryFromBuffer(buf = borrow! buf, offset = 0u32)
                let _ = buf.Release()
                ret st
            end

            func EncodeVersionAdvisoryOnChip
                buf : mut io.BufferCap
                net_id : u32
                epoch : u32
                min_v : u16
                max_v : u16
                reason : u16
                flags : u16
                has_nonzero_hash : u32
            yields u32
                var h = hjob.ZeroHash256()
                if has_nonzero_hash != 0u32 then
                    h = hjob.MakeHash256(w0 = 0xAAu64, w1 = 0xBBu64, w2 = 1u64, w3 = 2u64)
                end
                let adv = codec.VersionAdvisoryPacket with
                    responder_network_id = net_id
                    responder_network_epoch = epoch
                    responder_min_ver = min_v
                    responder_max_ver = max_v
                    reason_code = reason
                    flags = flags
                    sunset_notice_hash = h
                end
                let written = codec.EncodeVersionAdvisoryToBuffer(buf = borrow! buf, offset = 0u32, adv = adv)
                let _ = buf.Release()
                ret written
            end

            func Main yields u16 ret 0u16 end
            """;

        var linked = NativeNetworkCatalog.CompileAndLinkWithNetwork(
            driver,
            driverNamespace: "r906_gov_tests",
            extraRootTemplates:
            [
                "Main",
                "ProbeCryptoEd25519OnChip",
                "EncodeHdp3OnChip",
                "DecodeHdp3OnChip",
                "NegotiateVersionOnChip",
                "StageTranscriptOnChip",
                "VerifyTranscriptDigestOnChip",
                "TestRouterEpochQuarantineAndAdvisoryRateLimitOnChip",
                "EncodeHesnBodyOnChip",
                "StageHesnMessageOnChip",
                "AppendHesnSigOnChip",
                "StageHesnVerifySlotOnChip",
                "FinalizeHesnQuorumOnChip",
                "ExportCleanArchiveOnChip",
                "ValidateToxicArchiveEntryOnChip",
                "ImportArchiveOnChip",
                "RecomputeArchiveCrcOnChip",
                "TestBoundsOverflowResistanceOnChip",
                "TestRouterAuditFixesOnChip",
                "DecodeVersionAdvisoryOnChip",
                "EncodeVersionAdvisoryOnChip",
                "DeviceCap__Release",
                "BufferCap__Release",
            ]);

        Assert.NotNull(linked.Container);
        var val = IsaValidator.Validate(
            linked.Container!,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        return linked.Container!;
    });

    private static (ChipSimulator Sim, PeripheralBus Bus, CryptoEdgeActor Crypto, CapabilityToken CryptoCap, uint DevTag, uint BufTag)
        CreateChipWithCrypto(long rngSeed)
    {
        var container = GovContainer.Value;
        var sim = new ChipSimulator(
            container,
            SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false));
        var bus = new PeripheralBus(sim);
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, secureRandom: CreateDeterministicRng(rngSeed));
        var desc = bus.AttachPeripheral(crypto);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc.DeviceId).PayloadBytes.Span, out var cryptoCap));
        var devTag = NativeChipHarness.FindStructTagId(container, "DeviceCap__Release");
        var bufTag = NativeChipHarness.FindStructTagId(container, "BufferCap__Release");
        return (sim, bus, crypto, cryptoCap, devTag, bufTag);
    }

    private static uint ComputeIeeeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        return ~crc;
    }

    [Fact]
    public void Hdp3Beacon_RoundTrip_And_FailClosedNegativeControls_OnChip()
    {
        var container = GovContainer.Value;
        var (sim, bus, _, cryptoCap, _, bufTag) = CreateChipWithCrypto(9061);
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var buf));

        var encIdx = NativeChipHarness.FindTemplate(container, "EncodeHdp3OnChip");
        var decIdx = NativeChipHarness.FindTemplate(container, "DecodeHdp3OnChip");
        var t0 = sim.GetTile(0);

        // 1. Valid 72-byte "HDP3" beacon with HAS_SUNSET_NOTICE flag encodes & decodes bit-identically!
        t0.ResetTileGraph();
        var written = NativeChipHarness.RunTemplateOnTile0(
            sim,
            encIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(0x484D_4A31u), // "HMJ1"
                t0.AllocateImmU32Node(2u),
                t0.AllocateNum64U64Node(7UL),
                t0.AllocateImmU32Node(4318u),
                t0.AllocateImmU32Node(1u), // Hdp3FlagHasSunsetNotice
                t0.AllocateNum64U64Node(0x0248_4A00_0001_0001UL),
            ]).AsU32();
        Assert.Equal(72u, written);

        var raw = new byte[72];
        Assert.True(bus.Buffers.TryReadComputeBytes(buf, 0, raw, out _));
        Assert.Equal("HDP3", Encoding.ASCII.GetString(raw, 0, 4));
        Assert.Equal(ComputeIeeeCrc32(raw.AsSpan(0, 68)), BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(68, 4)));

        t0.ResetTileGraph();
        var dec = NativeChipHarness.RunTemplateOnTile0(sim, decIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]);
        Assert.Equal((ushort)0, dec.Left!.AsU16());
        Assert.Equal(0x484D_4A31u, dec.Right!.Left!.AsU32());
        Assert.Equal(2u, dec.Right.Right!.Left!.AsU32());
        Assert.Equal((ushort)1, dec.Right.Right.Right!.Left!.AsU16());
        Assert.Equal((ushort)2, dec.Right.Right.Right.Right!.Left!.AsU16());
        Assert.Equal((ushort)1, dec.Right.Right.Right.Right.Right!.AsU16());

        // 2. Negative control: 1-bit tamper -> ErrCodecCrcMismatch (0x830D)!
        var tampered = (byte[])raw.Clone();
        tampered[20] ^= 0x01;
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, tampered, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x830D, NativeChipHarness.RunTemplateOnTile0(sim, decIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).Left!.AsU16());

        // 3. Negative control: unknown flag bit (with valid CRC!) -> ErrCodecInvalidFlags (0x830C)!
        var badFlags = (byte[])raw.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badFlags.AsSpan(58, 2), 0x0002);
        BinaryPrimitives.WriteUInt32LittleEndian(badFlags.AsSpan(68, 4), ComputeIeeeCrc32(badFlags.AsSpan(0, 68)));
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, badFlags, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x830C, NativeChipHarness.RunTemplateOnTile0(sim, decIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).Left!.AsU16());

        // 4. Negative control: min_proto_ver == 0 or min_proto_ver > max_proto_ver -> 0x8543!
        var badMin0 = (byte[])raw.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badMin0.AsSpan(4, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(badMin0.AsSpan(68, 4), ComputeIeeeCrc32(badMin0.AsSpan(0, 68)));
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, badMin0, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8543, NativeChipHarness.RunTemplateOnTile0(sim, decIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).Left!.AsU16());

        var badRange = (byte[])raw.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badRange.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(badRange.AsSpan(6, 2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(badRange.AsSpan(68, 4), ComputeIeeeCrc32(badRange.AsSpan(0, 68)));
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, badRange, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8543, NativeChipHarness.RunTemplateOnTile0(sim, decIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).Left!.AsU16());

        // 5. Negative control: network_epoch == 0 -> 0x8542!
        var badEpoch0 = (byte[])raw.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badEpoch0.AsSpan(12, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(badEpoch0.AsSpan(68, 4), ComputeIeeeCrc32(badEpoch0.AsSpan(0, 68)));
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, badEpoch0, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8542, NativeChipHarness.RunTemplateOnTile0(sim, decIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).Left!.AsU16());
    }

    [Fact]
    public void VersionNegotiation_CrossEpochQuarantine_MitmDowngradeDefense_And_VersionAdvisoryAntiAmplification_OnChip()
    {
        var container = GovContainer.Value;
        var (sim, bus, _, cryptoCap, _, bufTag) = CreateChipWithCrypto(9062);
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var trBuf1));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var trBuf2));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var digBuf1));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var digBuf2));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var advBuf));

        var negIdx = NativeChipHarness.FindTemplate(container, "NegotiateVersionOnChip");
        var stageIdx = NativeChipHarness.FindTemplate(container, "StageTranscriptOnChip");
        var verDigIdx = NativeChipHarness.FindTemplate(container, "VerifyTranscriptDigestOnChip");
        var routerIdx = NativeChipHarness.FindTemplate(container, "TestRouterEpochQuarantineAndAdvisoryRateLimitOnChip");
        var t0 = sim.GetTile(0);

        (ushort Status, byte Chosen) RunNeg(uint iNet, uint iEp, ushort iMin, ushort iMax, uint lNet, uint lEp, ushort lMin, ushort lMax)
        {
            t0.ResetTileGraph();
            var res = NativeChipHarness.RunTemplateOnTile0(
                sim,
                negIdx,
                [
                    t0.AllocateImmU32Node(iNet),
                    t0.AllocateImmU32Node(iEp),
                    t0.AllocateImmU32Node(iMin),
                    t0.AllocateImmU32Node(iMax),
                    t0.AllocateImmU32Node(lNet),
                    t0.AllocateImmU32Node(lEp),
                    t0.AllocateImmU32Node(lMin),
                    t0.AllocateImmU32Node(lMax),
                ]);
            return (res.Left!.AsU16(), res.Right!.AsU8());
        }

        const uint hmj1 = 0x484D_4A31u;
        const uint hmjt = 0x484D_4A54u;

        // 1. Version negotiation & domain separation matrix.
        Assert.Equal(((ushort)0, (byte)2), RunNeg(hmj1, 1, 1, 2, hmj1, 1, 1, 2)); // v1..v2 vs v1..v2 -> 2
        Assert.Equal(((ushort)0, (byte)1), RunNeg(hmj1, 1, 1, 2, hmj1, 1, 1, 1)); // v1..v2 vs v1..v1 -> 1
        Assert.Equal(((ushort)0x8543, (byte)0), RunNeg(hmj1, 1, 1, 1, hmj1, 1, 2, 3)); // v1..v1 vs v2..v3 -> ErrProtocolVersionUnsupported
        Assert.Equal(((ushort)0x8541, (byte)0), RunNeg(hmjt, 1, 1, 2, hmj1, 1, 1, 2)); // Testnet vs Mainnet -> ErrNetworkIdMismatch
        Assert.Equal(((ushort)0x8542, (byte)0), RunNeg(hmj1, 1, 1, 2, hmj1, 2, 1, 2)); // Epoch 1 vs Epoch 2 -> ErrNetworkEpochMismatch

        // 2. MITM version downgrade defense: mutating init_max (2 -> 1) MUST break CryptoEdgeActor SHA-256 transcript verification (0x8544)!
        uint StageAndHash(BufferCap trBuf, BufferCap digBuf, byte chosen, uint epoch, ushort initMax, uint suitesMask)
        {
            t0.ResetTileGraph();
            var staged = NativeChipHarness.RunTemplateOnTile0(
                sim,
                stageIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, trBuf),
                    t0.AllocateImmU32Node(chosen),
                    t0.AllocateImmU32Node(hmj1),
                    t0.AllocateImmU32Node(epoch),
                    t0.AllocateImmU32Node(1u),
                    t0.AllocateImmU32Node(initMax),
                    t0.AllocateImmU32Node(1u),
                    t0.AllocateImmU32Node(2u),
                    t0.AllocateImmU32Node(suitesMask),
                ]);
            Assert.Equal((ushort)0, staged.Left!.AsU16());
            var len = staged.Right!.AsU32();
            Assert.Equal(108u, len);
            var hResp = bus.Send(
                cryptoCap,
                CryptoCommandIds.Sha256,
                CryptoDispatchMode.DmaBuffers,
                new CryptoDmaEnvelope(trBuf, 0, len, digBuf, 0, 64).Encode());
            Assert.True(hResp.Succeeded);
            return len;
        }

        // Honest v1..v2 pair -> matching digests!
        _ = StageAndHash(trBuf1, digBuf1, chosen: 2, epoch: 1, initMax: 2, suitesMask: 0x0007u);
        _ = StageAndHash(trBuf2, digBuf2, chosen: 2, epoch: 1, initMax: 2, suitesMask: 0x0007u);
        t0.ResetTileGraph();
        Assert.Equal((ushort)0, NativeChipHarness.RunTemplateOnTile0(
            sim,
            verDigIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, digBuf1),
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, digBuf2),
            ]).AsU16());

        // MITM downgrades init_max 2 -> 1 in transit -> ErrVersionDowngradeDetected (0x8544)!
        _ = StageAndHash(trBuf2, digBuf2, chosen: 1, epoch: 1, initMax: 1, suitesMask: 0x0007u);
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8544, NativeChipHarness.RunTemplateOnTile0(
            sim,
            verDigIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, digBuf1),
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, digBuf2),
            ]).AsU16());

        // MITM strips offered_suites_mask -> ErrVersionDowngradeDetected (0x8544)!
        _ = StageAndHash(trBuf2, digBuf2, chosen: 2, epoch: 1, initMax: 2, suitesMask: 0x0001u);
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8544, NativeChipHarness.RunTemplateOnTile0(
            sim,
            verDigIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, digBuf1),
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, digBuf2),
            ]).AsU16());

        // 3. Router cross-epoch quarantine + PktVersionAdvisory (88B < 128B HandshakeInit) + per-peer rate limit!
        t0.ResetTileGraph();
        var rOut = NativeChipHarness.RunTemplateOnTile0(
            sim,
            routerIdx,
            [NativeChipHarness.BuildBufferCapArg(sim, bufTag, advBuf)]);
        Assert.Equal((ushort)0x8542, rOut.Left!.AsU16()); // Epoch 1 rejected
        Assert.Equal((ushort)0x8541, rOut.Right!.Left!.AsU16()); // Testnet rejected
        Assert.Equal((ushort)0x8543, rOut.Right!.Right!.Left!.AsU16()); // v3..v4 rejected
        Assert.Equal((ushort)0, rOut.Right!.Right!.Right!.Left!.AsU16()); // Epoch 2 matching peer accepted
        Assert.Equal(1u, rOut.Right!.Right!.Right!.Right!.Left!.AsU32()); // PeerCount == 1 (incompatible peers NEVER inserted!)
        var wireLen = rOut.Right!.Right!.Right!.Right!.Right!.Left!.AsU32();
        Assert.Equal(88u, wireLen);
        Assert.True(wireLen < 128u, "PktVersionAdvisory wire frame (88B) must stay strictly smaller than HandshakeInit (128B).");
        Assert.Equal(0b1001u, rOut.Right!.Right!.Right!.Right!.Right!.Right!.Left!.AsU32()); // r0=true, r1=false, r2=false, r3=true
        Assert.Equal(1u, rOut.Right!.Right!.Right!.Right!.Right!.Right!.Right!.AsU32());
    }

    [Fact]
    public void HesnEpochSunsetNotice_ThreeOfFiveStewards_RealCryptoEdgeActor_And_ForgeryNegativeControls()
    {
        var container = GovContainer.Value;
        var (sim, bus, crypto, cryptoCap, devTag, bufTag) = CreateChipWithCrypto(9063);
        var t0 = sim.GetTile(0);

        // 0. Live @tcb_io_send hardware probe confirms CryptoEdgeActor supports Ed25519!
        var probeIdx = NativeChipHarness.FindTemplate(container, "ProbeCryptoEd25519OnChip");
        t0.ResetTileGraph();
        var edSupported = NativeChipHarness.RunTemplateOnTile0(
            sim,
            probeIdx,
            [NativeChipHarness.BuildDeviceCapArg(sim, devTag, crypto.ActorId, (ushort)DeviceKind.CryptoEngine, CapPermissions.All)]).AsU32();
        Assert.Equal(1u, edSupported);

        // 1. Dynamically generate 5 ephemeral Steward Ed25519 keypairs via CryptoEdgeActor (ZERO hardcoded private keys!).
        var stewardPubs = new byte[5][];
        var stewardPrivs = new byte[5][];
        var pubAnchorTable = new byte[5 * 32];
        for (var i = 0; i < 5; i++)
        {
            var kg = bus.Send(cryptoCap, CryptoCommandIds.Ed25519Keygen, CryptoDispatchMode.Inline);
            Assert.True(kg.Succeeded);
            stewardPubs[i] = kg.PayloadBytes.Span[..32].ToArray();
            stewardPrivs[i] = kg.PayloadBytes.Span.Slice(32, 32).ToArray();
            stewardPubs[i].CopyTo(pubAnchorTable.AsSpan(i * 32, 32));
        }

        // Also generate an unauthorized impostor Ed25519 keypair.
        var impKg = bus.Send(cryptoCap, CryptoCommandIds.Ed25519Keygen, CryptoDispatchMode.Inline);
        Assert.True(impKg.Succeeded);
        var impostorPriv = impKg.PayloadBytes.Span.Slice(32, 32).ToArray();

        // Allocate DMA buffers for HESN verification.
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 2048).PayloadBytes.Span, out var hesnBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 512).PayloadBytes.Span, out var reasonBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 512).PayloadBytes.Span, out var msgBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 128).PayloadBytes.Span, out var sigBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var pubkeysBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 1024).PayloadBytes.Span, out var verifyInBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 64).PayloadBytes.Span, out var verifyResBuf));
        Assert.True(bus.Buffers.TryWriteComputeBytes(pubkeysBuf, 0, pubAnchorTable, out _));

        var encBodyIdx = NativeChipHarness.FindTemplate(container, "EncodeHesnBodyOnChip");
        var stageMsgIdx = NativeChipHarness.FindTemplate(container, "StageHesnMessageOnChip");
        var appendSigIdx = NativeChipHarness.FindTemplate(container, "AppendHesnSigOnChip");
        var stageVerIdx = NativeChipHarness.FindTemplate(container, "StageHesnVerifySlotOnChip");
        var finQuorumIdx = NativeChipHarness.FindTemplate(container, "FinalizeHesnQuorumOnChip");

        (ushort Status, uint NewEpoch, byte Mask, byte Policy) VerifyHesnOnChip(uint totalHesnLen, byte sigCount, uint expectedNetId, uint expectedOldEpoch)
        {
            // Clear result DMA bytes before running hardware verification!
            var zeros = new byte[16];
            Assert.True(bus.Buffers.TryWriteComputeBytes(verifyResBuf, 0, zeros, out _));

            for (byte slot = 0; slot < sigCount; slot++)
            {
                t0.ResetTileGraph();
                var staged = NativeChipHarness.RunTemplateOnTile0(
                    sim,
                    stageVerIdx,
                    [
                        NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                        t0.AllocateImmU32Node(totalHesnLen),
                        NativeChipHarness.BuildBufferCapArg(sim, bufTag, pubkeysBuf),
                        t0.AllocateImmU32Node(slot),
                        NativeChipHarness.BuildBufferCapArg(sim, bufTag, verifyInBuf),
                    ]);
                var st = staged.Left!.AsU16();
                if (st != 0)
                {
                    return (st, 0u, 0, 0);
                }

                var verifyInLen = staged.Right!.Left!.AsU32();
                var verResp = bus.Send(
                    cryptoCap,
                    CryptoCommandIds.Ed25519Verify,
                    CryptoDispatchMode.DmaBuffers,
                    new CryptoDmaEnvelope(verifyInBuf, 0, verifyInLen, verifyResBuf, slot, 1).Encode());
                Assert.True(verResp.Succeeded);
            }

            t0.ResetTileGraph();
            var fin = NativeChipHarness.RunTemplateOnTile0(
                sim,
                finQuorumIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                    t0.AllocateImmU32Node(totalHesnLen),
                    t0.AllocateImmU32Node(expectedNetId),
                    t0.AllocateImmU32Node(expectedOldEpoch),
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, verifyResBuf),
                ]);
            return (fin.Left!.AsU16(), fin.Right!.Left!.AsU32(), fin.Right.Right!.Left!.AsU8(), fin.Right.Right.Right!.AsU8());
        }

        uint BuildSignedHesn(byte[] reasonBytes, byte[] stewardIndices, byte severity = 2, byte policy = 2, uint netId = 0x484D_4A31u, uint oldEp = 1u, uint newEp = 2u, byte[]? overrideFirstSignerPriv = null)
        {
            Assert.True(bus.Buffers.TryWriteComputeBytes(reasonBuf, 0, reasonBytes, out _));
            t0.ResetTileGraph();
            var bodyOut = NativeChipHarness.RunTemplateOnTile0(
                sim,
                encBodyIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, reasonBuf),
                    t0.AllocateImmU32Node(severity),
                    t0.AllocateImmU32Node(policy),
                    t0.AllocateImmU32Node((uint)stewardIndices.Length),
                    t0.AllocateImmU32Node(netId),
                    t0.AllocateImmU32Node(oldEp),
                    t0.AllocateImmU32Node(newEp),
                    t0.AllocateImmU32Node((uint)reasonBytes.Length),
                ]);
            Assert.Equal((ushort)0, bodyOut.Left!.AsU16());
            var bodyLen = bodyOut.Right!.AsU32();

            t0.ResetTileGraph();
            var msgOut = NativeChipHarness.RunTemplateOnTile0(
                sim,
                stageMsgIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                    t0.AllocateImmU32Node(bodyLen),
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, msgBuf),
                ]);
            Assert.Equal((ushort)0, msgOut.Left!.AsU16());
            var msgLen = msgOut.Right!.AsU32();
            var msgBytes = new byte[msgLen];
            Assert.True(bus.Buffers.TryReadComputeBytes(msgBuf, 0, msgBytes, out _));
            Assert.StartsWith("HERMJOLL-HESN-V1\0", Encoding.ASCII.GetString(msgBytes, 0, 17), StringComparison.Ordinal);

            var offset = bodyLen;
            for (var k = 0; k < stewardIndices.Length; k++)
            {
                var sIdx = stewardIndices[k];
                var priv = (k == 0 && overrideFirstSignerPriv is not null) ? overrideFirstSignerPriv : stewardPrivs[sIdx];
                var sigResp = bus.Send(cryptoCap, CryptoCommandIds.Ed25519Sign, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeEd25519Sign(priv, msgBytes));
                Assert.True(sigResp.Succeeded);
                Assert.True(bus.Buffers.TryWriteComputeBytes(sigBuf, 0, sigResp.PayloadBytes.Span, out _));
                t0.ResetTileGraph();
                var appSt = NativeChipHarness.RunTemplateOnTile0(
                    sim,
                    appendSigIdx,
                    [
                        NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                        t0.AllocateImmU32Node(offset),
                        t0.AllocateImmU32Node(sIdx),
                        NativeChipHarness.BuildBufferCapArg(sim, bufTag, sigBuf),
                    ]).AsU16();
                Assert.Equal((ushort)0, appSt);
                offset += 69u;
            }

            return offset;
        }

        // 2. Valid 3-of-5 Steward notice (stewards {0, 2, 4}) verifies cleanly on-chip!
        var reasonOk = Encoding.UTF8.GetBytes("Scheduled Epoch 2 cutover — upgrade to signed HNBI v2.");
        var total3 = BuildSignedHesn(reasonOk, [0, 2, 4]);
        var res3 = VerifyHesnOnChip(total3, 3, expectedNetId: 0x484D_4A31u, expectedOldEpoch: 1u);
        Assert.Equal((ushort)0, res3.Status);
        Assert.Equal(2u, res3.NewEpoch);
        Assert.Equal((byte)0b10101, res3.Mask);
        Assert.Equal((byte)2, res3.Policy);

        // 3. Valid 5-of-5 Steward notice also verifies cleanly!
        var total5 = BuildSignedHesn(reasonOk, [0, 1, 2, 3, 4]);
        var res5 = VerifyHesnOnChip(total5, 5, expectedNetId: 0x484D_4A31u, expectedOldEpoch: 1u);
        Assert.Equal((ushort)0, res5.Status);
        Assert.Equal((byte)0b11111, res5.Mask);

        // 4. Negative control: 1-bit tamper in reason_bytes AFTER signing -> CryptoEdgeActor fails closed (0x8545)!
        var validSnapshot = new byte[total3];
        _ = BuildSignedHesn(reasonOk, [0, 2, 4]);
        Assert.True(bus.Buffers.TryReadComputeBytes(hesnBuf, 0, validSnapshot, out _));

        var tamperReason = (byte[])validSnapshot.Clone();
        tamperReason[46] ^= 0x01; // flip 1 bit in reason_bytes!
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, tamperReason, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, 0x484D_4A31u, 1u).Status);

        // 5. Negative control: 1-bit tamper in signature bytes -> 0x8545!
        var tamperSig = (byte[])validSnapshot.Clone();
        tamperSig[total3 - 10] ^= 0x80;
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, tamperSig, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, 0x484D_4A31u, 1u).Status);

        // 6. Negative control: 2-of-5 signatures (below quorum) -> 0x8545!
        var twoSigs = new byte[total3 - 69];
        Array.Copy(validSnapshot, twoSigs, twoSigs.Length);
        twoSigs[7] = 2; // sig_count = 2
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, twoSigs, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip((uint)twoSigs.Length, 2, 0x484D_4A31u, 1u).Status);

        // 7. Negative control: duplicate steward_index ([0, 2, 2]) AND non-ascending ([2, 0, 4]) -> 0x8545!
        var dupIdx = (byte[])validSnapshot.Clone();
        var bodyLen3 = 46 + reasonOk.Length;
        dupIdx[bodyLen3 + (2 * 69)] = 2; // duplicate steward index 2!
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, dupIdx, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, 0x484D_4A31u, 1u).Status);

        var nonAscIdx = (byte[])validSnapshot.Clone();
        nonAscIdx[bodyLen3] = 2;
        nonAscIdx[bodyLen3 + 69] = 0; // descending order [2, 0, 4] rejected!
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, nonAscIdx, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, 0x484D_4A31u, 1u).Status);

        // 8. Negative control: steward_index >= 5 ([0, 2, 5]) -> 0x8545!
        var oobIdx = (byte[])validSnapshot.Clone();
        oobIdx[bodyLen3 + (2 * 69)] = 5;
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, oobIdx, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, 0x484D_4A31u, 1u).Status);

        // 9. Negative control: non-monotonic new_epoch != old_epoch + 1 (1 -> 3) -> 0x8545!
        var nonMono = (byte[])validSnapshot.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(nonMono.AsSpan(16, 4), 3u);
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, nonMono, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, 0x484D_4A31u, 1u).Status);

        // 10. Negative control: old_epoch == 0 -> 0x8545!
        var oldZero = (byte[])validSnapshot.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(oldZero.AsSpan(12, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(oldZero.AsSpan(16, 4), 1u);
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, oldZero, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, 0x484D_4A31u, 0u).Status);

        // 11. Negative control: invalid severity (4) & invalid policy (3) -> 0x8545!
        var badSev = (byte[])validSnapshot.Clone();
        badSev[5] = 4;
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, badSev, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, 0x484D_4A31u, 1u).Status);

        var badPol = (byte[])validSnapshot.Clone();
        badPol[6] = 3;
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, badPol, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, 0x484D_4A31u, 1u).Status);

        // 12. Negative control: control characters in reason_bytes (\n, \0, ESC 0x1B, DEL 0x7F, C1 U+0085) -> 0x8545!
        byte[][] badReasons =
        [
            [.. Encoding.ASCII.GetBytes("Epoch reset "), 0x0A],
            [.. Encoding.ASCII.GetBytes("Epoch reset "), 0x00],
            [.. Encoding.ASCII.GetBytes("Epoch reset "), 0x1B],
            [.. Encoding.ASCII.GetBytes("Epoch reset "), 0x7F],
            [.. Encoding.ASCII.GetBytes("Epoch reset "), 0xC2, 0x85], // C1 NEL U+0085
            [.. Encoding.ASCII.GetBytes("Epoch reset "), 0xFF],       // Invalid UTF-8 byte
        ];
        foreach (var ctrlReason in badReasons)
        {
            Assert.True(bus.Buffers.TryWriteComputeBytes(reasonBuf, 0, ctrlReason, out _));
            t0.ResetTileGraph();
            var badBody = NativeChipHarness.RunTemplateOnTile0(
                sim,
                encBodyIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, reasonBuf),
                    t0.AllocateImmU32Node(2u),
                    t0.AllocateImmU32Node(2u),
                    t0.AllocateImmU32Node(3u),
                    t0.AllocateImmU32Node(0x484D_4A31u),
                    t0.AllocateImmU32Node(1u),
                    t0.AllocateImmU32Node(2u),
                    t0.AllocateImmU32Node((uint)ctrlReason.Length),
                ]);
            Assert.Equal((ushort)0x8545, badBody.Left!.AsU16());
        }

        // 13. Negative control: forged signature from unauthorized impostor key -> 0x8545!
        var forgedLen = BuildSignedHesn(reasonOk, [0, 2, 4], overrideFirstSignerPriv: impostorPriv);
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(forgedLen, 3, 0x484D_4A31u, 1u).Status);

        // 14. Negative control: wrong expected_network_id (Testnet vs Mainnet) -> 0x8545!
        Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, validSnapshot, out _));
        Assert.Equal((ushort)0x8545, VerifyHesnOnChip(total3, 3, expectedNetId: 0x484D_4A54u, expectedOldEpoch: 1u).Status);
    }

    [Fact]
    public void HlarSelectiveLocalArchive_CleanUserDocsSucceed_And_ToxicOldEpochStateQuarantined()
    {
        var container = GovContainer.Value;
        var (sim, bus, _, cryptoCap, _, bufTag) = CreateChipWithCrypto(9064);
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 1024).PayloadBytes.Span, out var archBuf));

        var expIdx = NativeChipHarness.FindTemplate(container, "ExportCleanArchiveOnChip");
        var toxicIdx = NativeChipHarness.FindTemplate(container, "ValidateToxicArchiveEntryOnChip");
        var impIdx = NativeChipHarness.FindTemplate(container, "ImportArchiveOnChip");
        var crcIdx = NativeChipHarness.FindTemplate(container, "RecomputeArchiveCrcOnChip");
        var t0 = sim.GetTile(0);

        // 1. CleanSlateOnly policy forbids selective archive export -> ErrArchivePolicyForbidden (0x8549)!
        t0.ResetTileGraph();
        var cleanSlateOut = NativeChipHarness.RunTemplateOnTile0(
            sim,
            expIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, archBuf),
                t0.AllocateImmU32Node(1u), // CleanSlateOnly
            ]);
        Assert.Equal((ushort)0x8549, cleanSlateOut.Left!.AsU16());

        // 2. SelectiveLocalArchiveAllowed exports 3 clean local items (Document + Note + VerdandiCode) cleanly!
        t0.ResetTileGraph();
        var okExp = NativeChipHarness.RunTemplateOnTile0(
            sim,
            expIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, archBuf),
                t0.AllocateImmU32Node(2u), // SelectiveLocalArchiveAllowed
            ]);
        Assert.Equal((ushort)0, okExp.Left!.AsU16());
        var totalLen = okExp.Right!.AsU32();
        Assert.Equal(32u + (3u * 48u) + 4u, totalLen);

        var cleanBytes = new byte[totalLen];
        Assert.True(bus.Buffers.TryReadComputeBytes(archBuf, 0, cleanBytes, out _));
        Assert.Equal("HLAR", Encoding.ASCII.GetString(cleanBytes, 0, 4));

        // 3. Import into fresh Epoch 2 Mainnet vault SUCCEEDS with exact entry_count=3 and byte total=4096+1024+8192=13312!
        t0.ResetTileGraph();
        var okImp = NativeChipHarness.RunTemplateOnTile0(
            sim,
            impIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, archBuf),
                t0.AllocateImmU32Node(totalLen),
                t0.AllocateImmU32Node(0x484D_4A31u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(2u),
            ]);
        Assert.Equal((ushort)0, okImp.Left!.AsU16());
        Assert.Equal((ushort)3, okImp.Right!.Left!.AsU16());
        Assert.Equal(13312UL, okImp.Right.Right!.AsU64());

        // 4. Negative controls: ALL toxic old-epoch state classes & non-data HJOB kinds fail closed (ErrArchiveDisallowedKind = 0x8548)!
        (byte Kind, byte Cls, ushort Flags)[] toxicCases =
        [
            (1, 0x81, 0), // EnergyCreditBalance
            (1, 0x82, 0), // RemoteCachePin
            (1, 0x83, 0), // OldEpochKey
            (1, 0x84, 0), // SignedRootCredential
            (5, 1, 0),    // HJOB KindRegionImage
            (6, 1, 0),    // HJOB KindSignedRoot
            (1, 1, 1),    // Non-zero entry_flags
        ];
        foreach (var (kind, cls, flags) in toxicCases)
        {
            t0.ResetTileGraph();
            var st = NativeChipHarness.RunTemplateOnTile0(
                sim,
                toxicIdx,
                [
                    t0.AllocateImmU32Node(kind),
                    t0.AllocateImmU32Node(cls),
                    t0.AllocateImmU32Node(flags),
                ]).AsU16();
            Assert.Equal((ushort)0x8548, st);
        }

        // 5. Even a raw forged "HLAR" binary with a valid recomputed CRC smuggling EnergyCreditBalance (0x81) fails import (0x8548)!
        var smuggled = (byte[])cleanBytes.Clone();
        smuggled[32 + 33] = 0x81; // entry[0].entry_class = EnergyCreditBalance
        Assert.True(bus.Buffers.TryWriteComputeBytes(archBuf, 0, smuggled, out _));
        t0.ResetTileGraph();
        var recrc = NativeChipHarness.RunTemplateOnTile0(
            sim,
            crcIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, archBuf),
                t0.AllocateImmU32Node(3u),
            ]);
        Assert.Equal((ushort)0, recrc.Left!.AsU16());

        t0.ResetTileGraph();
        var smuggleImp = NativeChipHarness.RunTemplateOnTile0(
            sim,
            impIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, archBuf),
                t0.AllocateImmU32Node(totalLen),
                t0.AllocateImmU32Node(0x484D_4A31u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(2u),
            ]);
        Assert.Equal((ushort)0x8548, smuggleImp.Left!.AsU16());

        // 6. Wrong target epoch (3 vs 2) -> 0x8547; wrong CRC -> 0x854A!
        Assert.True(bus.Buffers.TryWriteComputeBytes(archBuf, 0, cleanBytes, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8547, NativeChipHarness.RunTemplateOnTile0(
            sim,
            impIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, archBuf),
                t0.AllocateImmU32Node(totalLen),
                t0.AllocateImmU32Node(0x484D_4A31u),
                t0.AllocateImmU32Node(3u),
                t0.AllocateImmU32Node(2u),
            ]).Left!.AsU16());

        var badCrc = (byte[])cleanBytes.Clone();
        badCrc[40] ^= 0xFF;
        Assert.True(bus.Buffers.TryWriteComputeBytes(archBuf, 0, badCrc, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x854A, NativeChipHarness.RunTemplateOnTile0(
            sim,
            impIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, archBuf),
                t0.AllocateImmU32Node(totalLen),
                t0.AllocateImmU32Node(0x484D_4A31u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(2u),
            ]).Left!.AsU16());
    }

    [Fact]
    public void SecurityAudit_Pass1_AllFindings_And_BoundaryControls_OnChip()
    {
        var container = GovContainer.Value;
        var (sim, bus, _, cryptoCap, _, bufTag) = CreateChipWithCrypto(9065);
        var t0 = sim.GetTile(0);

        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 1024).PayloadBytes.Span, out var buf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var auxBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 1024).PayloadBytes.Span, out var hesnBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 512).PayloadBytes.Span, out var reasonBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 512).PayloadBytes.Span, out var msgBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 128).PayloadBytes.Span, out var sigBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 256).PayloadBytes.Span, out var pubKeysBuf));
        Assert.True(BufferCap.TryReadFrom(bus.Send(cryptoCap, CryptoCommandIds.AllocBuffer, 1024).PayloadBytes.Span, out var verifyInBuf));

        // Build a genuine 3-of-5 signed HESN with ephemeral runtime keys to drive Finding 1 & Finding 8 boundary tests!
        var pubs = new byte[5 * 32];
        var privs = new byte[5][];
        for (var i = 0; i < 5; i++)
        {
            var kg = bus.Send(cryptoCap, CryptoCommandIds.Ed25519Keygen, CryptoDispatchMode.Inline);
            Assert.True(kg.Succeeded);
            kg.PayloadBytes.Span[..32].CopyTo(pubs.AsSpan(i * 32, 32));
            privs[i] = kg.PayloadBytes.Span.Slice(32, 32).ToArray();
        }

        Assert.True(bus.Buffers.TryWriteComputeBytes(pubKeysBuf, 0, pubs, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(auxBuf, 0, pubs, out _)); // non-zero pubkeys for Finding 1 s6 test

        var reason = Encoding.UTF8.GetBytes("Audit boundary check");
        Assert.True(bus.Buffers.TryWriteComputeBytes(reasonBuf, 0, reason, out _));
        t0.ResetTileGraph();
        var bodyLen = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "EncodeHesnBodyOnChip"),
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, reasonBuf),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(3u),
                t0.AllocateImmU32Node(0x484D_4A31u),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node((uint)reason.Length),
            ]).Right!.AsU32();
        t0.ResetTileGraph();
        var msgLen = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "StageHesnMessageOnChip"),
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                t0.AllocateImmU32Node(bodyLen),
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, msgBuf),
            ]).Right!.AsU32();
        var msgBytes = new byte[msgLen];
        Assert.True(bus.Buffers.TryReadComputeBytes(msgBuf, 0, msgBytes, out _));

        var off = bodyLen;
        foreach (var sIdx in new byte[] { 0, 2, 4 })
        {
            var sigResp = bus.Send(cryptoCap, CryptoCommandIds.Ed25519Sign, CryptoDispatchMode.Inline, CryptoWireCodec.EncodeEd25519Sign(privs[sIdx], msgBytes));
            Assert.True(sigResp.Succeeded);
            Assert.True(bus.Buffers.TryWriteComputeBytes(sigBuf, 0, sigResp.PayloadBytes.Span, out _));
            t0.ResetTileGraph();
            Assert.Equal((ushort)0, NativeChipHarness.RunTemplateOnTile0(
                sim,
                NativeChipHarness.FindTemplate(container, "AppendHesnSigOnChip"),
                [
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                    t0.AllocateImmU32Node(off),
                    t0.AllocateImmU32Node(sIdx),
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, sigBuf),
                ]).AsU16());
            off += 69u;
        }

        var hesnLen = off;
        var validHesn = new byte[hesnLen];
        Assert.True(bus.Buffers.TryReadComputeBytes(hesnBuf, 0, validHesn, out _));

        // 1. Finding 1: ALL 12 eager-or bounds checks & archive_offset = 0xFFFF_FFF0u32 return clean error codes (ZERO Err(Overflow)!)
        t0.ResetTileGraph();
        var bOut = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "TestBoundsOverflowResistanceOnChip"),
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf),
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, auxBuf),
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                t0.AllocateImmU32Node(hesnLen),
            ]);
        Assert.Equal(SimValueKind.U16, bOut.Left!.Kind);
        Assert.Equal((ushort)0x8545, bOut.Left!.AsU16()); // s1
        Assert.Equal((ushort)0x8545, bOut.Right!.Left!.AsU16()); // s2
        Assert.Equal((ushort)0x8545, bOut.Right!.Right!.Left!.AsU16()); // s3
        Assert.Equal((ushort)0x8545, bOut.Right!.Right!.Right!.Left!.AsU16()); // s4
        Assert.Equal((ushort)0x8545, bOut.Right!.Right!.Right!.Right!.Left!.AsU16()); // s5
        Assert.Equal((ushort)0x8545, bOut.Right!.Right!.Right!.Right!.Right!.Left!.AsU16()); // s6
        Assert.Equal((ushort)0x8545, bOut.Right!.Right!.Right!.Right!.Right!.Right!.Left!.AsU16()); // s7
        Assert.Equal((ushort)0x8546, bOut.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Left!.AsU16()); // s8
        Assert.Equal((ushort)0x8546, bOut.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Left!.AsU16()); // s9 (0xFFFF_FFF0u32!)
        Assert.Equal((ushort)0x8546, bOut.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Left!.AsU16()); // s10 (0xFFFF_FFF0u32!)
        Assert.Equal((ushort)0x8546, bOut.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Left!.AsU16()); // s11
        Assert.Equal((ushort)0x8546, bOut.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.Right!.AsU16()); // s12

        // 2. Findings 3 & 5: 17-source CanEmitVersionAdvisory non-eviction + Established HDP3 version protection + CloseSession/reboot reset!
        t0.ResetTileGraph();
        var rAud = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "TestRouterAuditFixesOnChip"),
            []);
        Assert.Equal(0b1111u, rAud.Left!.AsU32()); // all 4 CanEmitVersionAdvisory checks pass
        Assert.Equal((byte)2, rAud.Right!.Left!.AsU8()); // ret_ver_during_est stays 2
        Assert.Equal((byte)2, rAud.Right!.Right!.Left!.AsU8()); // peer_negotiated_ver stays 2 after spoofed unsigned HDP3!
        Assert.Equal((byte)0, rAud.Right!.Right!.Right!.Left!.AsU8()); // CloseSession clears to 0
        Assert.Equal((byte)0, rAud.Right!.Right!.Right!.Right!.Left!.AsU8()); // Reboot clears to 0
        Assert.Equal((byte)2, rAud.Right!.Right!.Right!.Right!.Right!.Left!.AsU8()); // Client-initiator preserves negotiated ver=2 across Begin/CompleteClientHandshake!
        Assert.Equal((byte)2, rAud.Right!.Right!.Right!.Right!.Right!.Right!.AsU8()); // Client-initiator resists spoofed unsigned v1..v1 HDP3!

        // 3. Finding 4: Duplicate ContentHash in "HLAR" (even with valid recomputed CRC!) fails closed with 0x8546!
        t0.ResetTileGraph();
        var expArch = NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "ExportCleanArchiveOnChip"),
            [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf), t0.AllocateImmU32Node(2u)]);
        Assert.Equal((ushort)0, expArch.Left!.AsU16());
        var archLen = expArch.Right!.AsU32();
        var dupArch = new byte[archLen];
        Assert.True(bus.Buffers.TryReadComputeBytes(buf, 0, dupArch, out _));
        // Overwrite entry[2]'s 32B content_hash with entry[0]'s 32B content_hash, then recompute valid CRC!
        Array.Copy(dupArch, 32, dupArch, 32 + (2 * 48), 32);
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, dupArch, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0, NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "RecomputeArchiveCrcOnChip"),
            [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf), t0.AllocateImmU32Node(3u)]).Left!.AsU16());
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8546, NativeChipHarness.RunTemplateOnTile0(
            sim,
            NativeChipHarness.FindTemplate(container, "ImportArchiveOnChip"),
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf),
                t0.AllocateImmU32Node(archLen),
                t0.AllocateImmU32Node(0x484D_4A31u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(2u),
            ]).Left!.AsU16());

        // 4. Finding 6: StageEpochHandshakeTranscript rejects mismatched chosen_ver (0x8544) & disjoint ranges (0x8543)!
        var stageIdx = NativeChipHarness.FindTemplate(container, "StageTranscriptOnChip");
        t0.ResetTileGraph();
        var mismatchChosen = NativeChipHarness.RunTemplateOnTile0(
            sim,
            stageIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf),
                t0.AllocateImmU32Node(1u), // mismatched! v1..v2 vs v1..v2 negotiates 2, NOT 1!
                t0.AllocateImmU32Node(0x484D_4A31u),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(7u),
            ]);
        Assert.Equal((ushort)0x8544, mismatchChosen.Left!.AsU16());

        t0.ResetTileGraph();
        var disjointTranscript = NativeChipHarness.RunTemplateOnTile0(
            sim,
            stageIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(0x484D_4A31u),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(3u),
                t0.AllocateImmU32Node(7u),
            ]);
        Assert.Equal((ushort)0x8543, disjointTranscript.Left!.AsU16());

        // 5. Finding 8 boundary cases: HDP3 network_id==0, HESN edge cases (old_epoch==u32.MaxValue, sunset<issued,
        //    reason_len>256, trailing garbage, sig_alg!=1, sig_len!=64, zero Steward pubkey), and VersionAdvisoryPacket controls!
        var decHdp3Idx = NativeChipHarness.FindTemplate(container, "DecodeHdp3OnChip");
        var badNet0Beacon = new byte[72];
        Encoding.ASCII.GetBytes("HDP3").CopyTo(badNet0Beacon, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(badNet0Beacon.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(badNet0Beacon.AsSpan(6, 2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(badNet0Beacon.AsSpan(8, 4), 0u); // network_id == 0!
        BinaryPrimitives.WriteUInt32LittleEndian(badNet0Beacon.AsSpan(12, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(badNet0Beacon.AsSpan(68, 4), ComputeIeeeCrc32(badNet0Beacon.AsSpan(0, 68)));
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, badNet0Beacon, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8541, NativeChipHarness.RunTemplateOnTile0(sim, decHdp3Idx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).Left!.AsU16());

        var stageVerIdx = NativeChipHarness.FindTemplate(container, "StageHesnVerifySlotOnChip");
        ushort RunStageSlot(byte[] mutatedHesn, uint claimedLen, BufferCap pkBuf)
        {
            Assert.True(bus.Buffers.TryWriteComputeBytes(hesnBuf, 0, mutatedHesn, out _));
            t0.ResetTileGraph();
            return NativeChipHarness.RunTemplateOnTile0(
                sim,
                stageVerIdx,
                [
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, hesnBuf),
                    t0.AllocateImmU32Node(claimedLen),
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, pkBuf),
                    t0.AllocateImmU32Node(0u),
                    NativeChipHarness.BuildBufferCapArg(sim, bufTag, verifyInBuf),
                ]).Left!.AsU16();
        }

        // old_epoch == u32.MaxValue -> 0x8545 (zero overflow!)
        var maxEpochHesn = (byte[])validHesn.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(maxEpochHesn.AsSpan(12, 4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(maxEpochHesn.AsSpan(16, 4), 0u);
        Assert.Equal((ushort)0x8545, RunStageSlot(maxEpochHesn, hesnLen, pubKeysBuf));

        // sunset_jd_ticks < issued_jd_ticks -> 0x8545
        var badSunsetHesn = (byte[])validHesn.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(badSunsetHesn.AsSpan(20, 8), 5000UL);
        BinaryPrimitives.WriteUInt64LittleEndian(badSunsetHesn.AsSpan(28, 8), 4999UL);
        Assert.Equal((ushort)0x8545, RunStageSlot(badSunsetHesn, hesnLen, pubKeysBuf));

        // reason_len > 256 -> 0x8545
        var badRlenHesn = (byte[])validHesn.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badRlenHesn.AsSpan(44, 2), 257);
        Assert.Equal((ushort)0x8545, RunStageSlot(badRlenHesn, hesnLen, pubKeysBuf));

        // trailing garbage byte (hesnLen + 1) -> 0x8545
        var trailingHesn = new byte[hesnLen + 1];
        Array.Copy(validHesn, trailingHesn, validHesn.Length);
        trailingHesn[^1] = 0xAA;
        Assert.Equal((ushort)0x8545, RunStageSlot(trailingHesn, hesnLen + 1u, pubKeysBuf));

        // sig_alg != 1 -> 0x8545
        var badAlgHesn = (byte[])validHesn.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badAlgHesn.AsSpan((int)bodyLen + 1, 2), 2);
        Assert.Equal((ushort)0x8545, RunStageSlot(badAlgHesn, hesnLen, pubKeysBuf));

        // sig_len != 64 -> 0x8545
        var badSlenHesn = (byte[])validHesn.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badSlenHesn.AsSpan((int)bodyLen + 3, 2), 63);
        Assert.Equal((ushort)0x8545, RunStageSlot(badSlenHesn, hesnLen, pubKeysBuf));

        // Zero Steward pubkey in steward_pubkeys_dma -> 0x8545
        var zeroPubs = new byte[5 * 32];
        Assert.True(bus.Buffers.TryWriteComputeBytes(auxBuf, 0, zeroPubs, out _));
        Assert.Equal((ushort)0x8545, RunStageSlot(validHesn, hesnLen, auxBuf));

        // VersionAdvisoryPacket negative controls: tampered CRC (0x830D), unknown flags (0x830C), zero hash with HAS_SUNSET_NOTICE (0x8545), invalid reason (0x8304)!
        var encAdvIdx = NativeChipHarness.FindTemplate(container, "EncodeVersionAdvisoryOnChip");
        var decAdvIdx = NativeChipHarness.FindTemplate(container, "DecodeVersionAdvisoryOnChip");
        t0.ResetTileGraph();
        var advWritten = NativeChipHarness.RunTemplateOnTile0(
            sim,
            encAdvIdx,
            [
                NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf),
                t0.AllocateImmU32Node(0x484D_4A31u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(1u),
                t0.AllocateImmU32Node(2u),
                t0.AllocateImmU32Node(0x8542u),
                t0.AllocateImmU32Node(1u), // HAS_SUNSET_NOTICE
                t0.AllocateImmU32Node(1u), // non-zero hash
            ]).AsU32();
        Assert.Equal(56u, advWritten);
        var advBytes = new byte[56];
        Assert.True(bus.Buffers.TryReadComputeBytes(buf, 0, advBytes, out _));

        // Tampered CRC -> 0x830D
        var advBadCrc = (byte[])advBytes.Clone();
        advBadCrc[0] ^= 0x01;
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, advBadCrc, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x830D, NativeChipHarness.RunTemplateOnTile0(sim, decAdvIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).AsU16());

        // Unknown flag bit (with valid CRC!) -> 0x830C
        var advBadFlags = (byte[])advBytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(advBadFlags.AsSpan(14, 2), 0x0002);
        BinaryPrimitives.WriteUInt32LittleEndian(advBadFlags.AsSpan(52, 4), ComputeIeeeCrc32(advBadFlags.AsSpan(0, 52)));
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, advBadFlags, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x830C, NativeChipHarness.RunTemplateOnTile0(sim, decAdvIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).AsU16());

        // HAS_SUNSET_NOTICE with zero sunset_notice_hash (with valid CRC!) -> 0x8545
        var advZeroHash = (byte[])advBytes.Clone();
        advZeroHash.AsSpan(16, 32).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(advZeroHash.AsSpan(52, 4), ComputeIeeeCrc32(advZeroHash.AsSpan(0, 52)));
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, advZeroHash, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8545, NativeChipHarness.RunTemplateOnTile0(sim, decAdvIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).AsU16());

        // Invalid reason_code (0x9999, with valid CRC!) -> 0x8304
        var advBadReason = (byte[])advBytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(advBadReason.AsSpan(12, 2), 0x9999);
        BinaryPrimitives.WriteUInt32LittleEndian(advBadReason.AsSpan(52, 4), ComputeIeeeCrc32(advBadReason.AsSpan(0, 52)));
        Assert.True(bus.Buffers.TryWriteComputeBytes(buf, 0, advBadReason, out _));
        t0.ResetTileGraph();
        Assert.Equal((ushort)0x8304, NativeChipHarness.RunTemplateOnTile0(sim, decAdvIdx, [NativeChipHarness.BuildBufferCapArg(sim, bufTag, buf)]).AsU16());
    }
}
