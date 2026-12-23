using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.Native.Microkernel;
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

namespace Hermjoll.Native.Kernel.Tests;

/// <summary>
/// Zero-mock on-chip verification of <c>kernel/legal_cap</c> (<c>SPEC-GOV-LEGAL-PROCESS</c>, Accepted — Option A):
/// canonical <c>"HLGC"</c> v1 encoding/decoding, fail-closed <c>3-of-5</c> threshold Ed25519 verification via live
/// <see cref="CryptoEdgeActor"/> on <see cref="ChipSimulator"/>, every required security negative control,
/// and bounded <c>WarrantAuditLog</c> statutory sealing enforcement.
/// ZERO private keys are hardcoded — all custodian Ed25519 keys are generated ephemerally at test runtime!
/// </summary>
public sealed class R905LegalProcessTests
{
    private const ushort LegalCapOk = 0x0000;
    private const ushort ErrLegalWildcardForbidden = 0x8501;
    private const ushort ErrLegalWriteOrDelegateForbidden = 0x8502;
    private const ushort ErrLegalThresholdNotMet = 0x8503;
    private const ushort ErrLegalWindowInvalidOrExpired = 0x8504;
    private const ushort ErrLegalMissingTransparencyLog = 0x8505;
    private const ushort ErrLegalAnchorMismatch = 0x8506;
    private const ushort ErrLegalPersonalDomainForbidden = 0x8507;
    private const ushort ErrLegalMalformedWire = 0x8508;

    private const byte DomainKindPersonal = 1;
    private const byte DomainKindOrgHosted = 2;
    private const byte ScopeSinglePersona = 1;
    private const byte ScopeSingleDomain = 2;
    private const ushort RequiredFlags = 0x0003; // READ_ONLY | NON_DELEGATABLE
    private const ulong TicksPerDay = 86_400_000UL;
    private const ulong MaxWindowTicks = 90UL * TicksPerDay;

    private const string HlgcDriverSource = """
        import std/io as io
        import kernel/legal_cap as lc

        func StagePreimageOnChip
            hlgc_buf : mut io.BufferCap
            preimage_buf : mut io.BufferCap
        yields (u16, u32)
            let res = lc.StageHlgcSigningPreimage(
                hlgc_buf = borrow! hlgc_buf,
                hlgc_off = 0u32,
                out_buf = borrow! preimage_buf,
                out_off = 0u32)
            let _ = hlgc_buf.Release()
            let _ = preimage_buf.Release()
            ret res
        end

        func StageVerifyInputOnChip
            hlgc_buf : mut io.BufferCap
            entry_index : u8
            pubkeys_buf : mut io.BufferCap
            total_n : u8
            digest_buf : mut io.BufferCap
            verify_in_buf : mut io.BufferCap
        yields (u16, u32, u8)
            let res = lc.StageHlgcCustodianVerifyInput(
                hlgc_buf = borrow! hlgc_buf,
                hlgc_off = 0u32,
                entry_index = entry_index,
                custodian_pubkeys_buf = borrow! pubkeys_buf,
                pubkeys_off = 0u32,
                total_n = total_n,
                digest_buf = borrow! digest_buf,
                digest_off = 0u32,
                out_buf = borrow! verify_in_buf,
                out_off = 0u32)
            let _ = hlgc_buf.Release()
            let _ = pubkeys_buf.Release()
            let _ = digest_buf.Release()
            let _ = verify_in_buf.Release()
            ret res
        end

        func VerifyTokenOnChip
            hlgc_buf : mut io.BufferCap
            hlgc_len : u32
            expected_net_id : u32
            expected_epoch : u32
            target_domain_kind : u8
            expected_anchor_buf : mut io.BufferCap
            threshold_m : u8
            total_n : u8
            now_ticks : u64
            hw_verify_results_buf : mut io.BufferCap
        yields (u16, u8)
            let res = lc.VerifyLegalReadCapOnChip(
                hlgc_buf = borrow! hlgc_buf,
                hlgc_off = 0u32,
                hlgc_len = hlgc_len,
                expected_net_id = expected_net_id,
                expected_epoch = expected_epoch,
                target_domain_kind = target_domain_kind,
                expected_anchor_buf = borrow! expected_anchor_buf,
                expected_anchor_off = 0u32,
                threshold_m = threshold_m,
                total_n = total_n,
                now_ticks = now_ticks,
                hw_verify_results_buf = borrow! hw_verify_results_buf,
                results_off = 0u32)
            let _ = hlgc_buf.Release()
            let _ = expected_anchor_buf.Release()
            let _ = hw_verify_results_buf.Release()
            ret res
        end

        func EncodeHeaderAndSigOnChip
            hlgc_buf : mut io.BufferCap
            sig_buf : mut io.BufferCap
            scope_kind : u8
            net_id : u32
            net_epoch : u32
            anchor_w0 : u64
            target_w0 : u64
            not_before : u64
            not_after : u64
            tlog_w0 : u64
            sig_count : u8
            entry_idx : u8
            custodian_idx : u8
        yields (u16, u16, u8, u16)
            let hdr = lc.LegalReadCapHeader with
                version = lc.HlgcVersion1()
                scope_kind = scope_kind
                flags = lc.RequiredLegalFlags()
                network_id = net_id
                network_epoch = net_epoch
                anchor_w0 = anchor_w0
                anchor_w1 = 0x1111_2222_3333_4444u64
                anchor_w2 = 0x5555_6666_7777_8888u64
                anchor_w3 = 0x9999_AAAA_BBBB_CCCCu64
                target_w0 = target_w0
                target_w1 = 0x1020_3040_5060_7080u64
                target_w2 = 0x8070_6050_4030_2010u64
                target_w3 = 0xCAFE_BABE_DEAD_BEEFu64
                not_before_jd_ticks = not_before
                not_after_jd_ticks = not_after
                warrant_log_w0 = tlog_w0
                warrant_log_w1 = 0xAAAA_BBBB_CCCC_DDDDu64
                warrant_log_w2 = 0x1234_5678_9ABC_DEF0u64
                warrant_log_w3 = 0x0FED_CBA9_8765_4321u64
                sig_count = sig_count
                reserved0 = 0u8
                reserved1 = 0u8
                reserved2 = 0u8
            end
            let enc_st = lc.EncodeLegalReadCapHeaderToBuffer(buf = borrow! hlgc_buf, offset = 0u32, hdr = hdr)
            let sig_st = lc.EncodeCustodianSigEntryToBuffer(
                buf = borrow! hlgc_buf,
                hlgc_offset = 0u32,
                entry_index = entry_idx,
                custodian_index = custodian_idx,
                sig_alg = lc.SigAlgEd25519(),
                sig_len = lc.Ed25519SigBytes(),
                sig_buf = borrow! sig_buf,
                sig_offset = 0u32)
            let (dec_st, dec_hdr) = lc.DecodeLegalReadCapHeaderFromBuffer(buf = borrow! hlgc_buf, offset = 0u32, length = 132u32 + (sig_count.ToU32() * 69u32))
            let _ = hlgc_buf.Release()
            let _ = sig_buf.Release()
            ret (enc_st, sig_st, dec_hdr.scope_kind, dec_st)
        end

        func Main yields bool
            ret lc.HlgcMagic() == 0x4347_4C48u32
        end
        """;

    private static readonly Lazy<LaeradrContainer> CompiledHlgcContainer = new(() =>
    {
        var linked = NativeMicrokernelCatalog.CompileAndLinkWithKernel(
            HlgcDriverSource,
            driverNamespace: "hlgc_driver",
            extraRootTemplates:
            [
                "Main",
                "StagePreimageOnChip",
                "StageVerifyInputOnChip",
                "VerifyTokenOnChip",
                "EncodeHeaderAndSigOnChip",
            ]);
        var container = linked.Container!;
        var val = IsaValidator.Validate(
            container,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        return container;
    });

    private static SecureRandom CreateEphemeralRng()
    {
        // Runtime-fresh ephemeral entropy — ZERO hardcoded secrets!
        var seed = RandomNumberGenerator.GetBytes(32);
        var gen = new DigestRandomGenerator(new Sha256Digest());
        gen.AddSeedMaterial(seed);
        return new SecureRandom(gen);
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

        throw new InvalidOperationException($"Template '{name}' not found.");
    }

    private static uint FindStructTagId(LaeradrContainer container, string methodTemplateName)
    {
        var idx = FindTemplate(container, methodTemplateName);
        foreach (var node in container.Templates[(int)idx].Nodes)
        {
            if (node.Kind == NodeKind.Tag)
            {
                return (uint)node.Payload;
            }
        }

        throw new InvalidOperationException($"Struct TAG not found in '{methodTemplateName}'.");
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

    private static int BuildBufferCapArg(ChipSimulator sim, uint bufferCapTag, BufferCap cap)
    {
        var tile0 = sim.GetTile(0);
        var raw = sim.CreateBufferCapability(0, cap.BufferId, cap.Generation, cap.Permissions);
        var payload = PackTuple(tile0, [raw, tile0.AllocateImmU32Node((uint)cap.ByteLength)]);
        var tag = tile0.AllocateTagNode(bufferCapTag);
        tile0.LinkPorts(PortValue.FromSlot(tag, PortSlot.Aux0), PortValue.FromSlot(payload, PortSlot.Principal));
        return tag;
    }

    private static SimValue RunTemplateOnTile0(ChipSimulator sim, uint templateIdx, ReadOnlySpan<int> argSlots)
    {
        var tile0 = sim.GetTile(0);
        var args = PackTuple(tile0, argSlots);
        tile0.LoadTemplateWithRoots(templateIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim.RunParallel(maxSteps: 1_000_000, epochBatchSize: 64);
        Assert.True(res.ReachedNormalForm, $"Template {templateIdx} did not reach normal form.");
        var outVal = sim.ReadRootValue(0);
        Assert.NotEqual(SimValueKind.Err, outVal.Kind);
        return outVal;
    }

    private sealed class HlgcTestFixture
    {
        public required ChipSimulator Sim { get; init; }
        public required PeripheralBus Bus { get; init; }
        public required CryptoEdgeActor Crypto { get; init; }
        public required CapabilityToken CryptoCap { get; init; }
        public required uint BufferCapTag { get; init; }
        public required uint StagePreimageIdx { get; init; }
        public required uint StageVerifyIdx { get; init; }
        public required uint VerifyTokenIdx { get; init; }
        public required BufferCap HlgcBuf { get; init; }
        public required BufferCap AnchorBuf { get; init; }
        public required BufferCap PubkeysBuf { get; init; }
        public required BufferCap PreimageBuf { get; init; }
        public required BufferCap DigestBuf { get; init; }
        public required BufferCap VerifyInBuf { get; init; }
        public required BufferCap VerifyResultsBuf { get; init; }
        public required byte[][] CustodianPubKeys { get; init; }
        public required byte[][] CustodianPrivKeys { get; init; }
        public required byte[] AnchorId { get; init; }
        public required byte[] TargetPrincipalId { get; init; }
        public required byte[] WarrantLogCommitment { get; init; }

        public byte[] BuildSignedHlgcToken(
            byte scopeKind,
            ushort flags,
            uint netId,
            uint netEpoch,
            byte[] anchorId,
            byte[] targetPrincipalId,
            ulong notBefore,
            ulong notAfter,
            byte[] warrantLogCommitment,
            byte[] custodianIndices,
            byte version = 1,
            byte reserved0 = 0,
            ushort sigAlg = 1,
            ushort sigLen = 64,
            int? signWithWrongKeyEntry = null)
        {
            var totalLen = 132 + (custodianIndices.Length * 69);
            var token = new byte[totalLen];
            BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(0, 4), 0x4347_4C48u); // "HLGC"
            token[4] = version;
            token[5] = scopeKind;
            BinaryPrimitives.WriteUInt16LittleEndian(token.AsSpan(6, 2), flags);
            BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(8, 4), netId);
            BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(12, 4), netEpoch);
            anchorId.CopyTo(token.AsSpan(16, 32));
            targetPrincipalId.CopyTo(token.AsSpan(48, 32));
            BinaryPrimitives.WriteUInt64LittleEndian(token.AsSpan(80, 8), notBefore);
            BinaryPrimitives.WriteUInt64LittleEndian(token.AsSpan(88, 8), notAfter);
            warrantLogCommitment.CopyTo(token.AsSpan(96, 32));
            token[128] = (byte)custodianIndices.Length;
            token[129] = reserved0;
            token[130] = 0;
            token[131] = 0;

            // Compute exact SHA-256 over "HERMJOLL-HLGC-V1\0" || header[0..128] via live hardware CryptoEdgeActor!
            var preimage = new byte[17 + 128];
            Encoding.ASCII.GetBytes("HERMJOLL-HLGC-V1\0").CopyTo(preimage, 0);
            token.AsSpan(0, 128).CopyTo(preimage.AsSpan(17, 128));
            var shaResp = Bus.Send(CryptoCap, CryptoCommandIds.Sha256, CryptoDispatchMode.Inline, preimage);
            Assert.True(shaResp.Succeeded);
            var digest = shaResp.PayloadBytes.ToArray();

            for (var i = 0; i < custodianIndices.Length; i++)
            {
                var entryOff = 132 + (i * 69);
                var cIdx = custodianIndices[i];
                token[entryOff] = cIdx;
                BinaryPrimitives.WriteUInt16LittleEndian(token.AsSpan(entryOff + 1, 2), sigAlg);
                BinaryPrimitives.WriteUInt16LittleEndian(token.AsSpan(entryOff + 3, 2), sigLen);

                var keySlot = signWithWrongKeyEntry == i
                    ? (cIdx + 1) % CustodianPrivKeys.Length
                    : cIdx % CustodianPrivKeys.Length;
                var signInput = CryptoWireCodec.EncodeEd25519Sign(CustodianPrivKeys[keySlot], digest);
                var signResp = Bus.Send(CryptoCap, CryptoCommandIds.Ed25519Sign, CryptoDispatchMode.Inline, signInput);
                Assert.True(signResp.Succeeded);
                signResp.PayloadBytes.Span.CopyTo(token.AsSpan(entryOff + 5, 64));
            }

            return token;
        }

        public (ushort Status, byte VerifiedCount) RunFullHardwareVerifyPipeline(
            byte[] tokenBytes,
            uint expectedNetId,
            uint expectedEpoch,
            byte targetDomainKind,
            byte[] expectedAnchorId,
            byte thresholdM,
            byte totalN,
            ulong nowTicks)
        {
            Assert.True(Bus.Buffers.TryWriteComputeBytes(HlgcBuf, 0, tokenBytes, out _));
            Assert.True(Bus.Buffers.TryWriteComputeBytes(AnchorBuf, 0, expectedAnchorId, out _));
            Assert.True(Bus.Buffers.TryWriteComputeBytes(VerifyResultsBuf, 0, new byte[64], out _));

            // 1. Stage canonical 145-byte preimage via native Verdandi kernel/legal_cap on Tile 0!
            if (tokenBytes.Length >= 132)
            {
                Sim.GetTile(0).ResetTileGraph();
                var stagePre = RunTemplateOnTile0(
                    Sim,
                    StagePreimageIdx,
                    [
                        BuildBufferCapArg(Sim, BufferCapTag, HlgcBuf),
                        BuildBufferCapArg(Sim, BufferCapTag, PreimageBuf),
                    ]);
                Assert.Equal(LegalCapOk, stagePre.Left!.AsU16());
                var preLen = stagePre.Right!.AsU32();
                Assert.Equal(145u, preLen);

                // Compute real SHA-256 digest via hardware CryptoEdgeActor DMA!
                var shaDma = Bus.Send(
                    CryptoCap,
                    CryptoCommandIds.Sha256,
                    CryptoDispatchMode.DmaBuffers,
                    new CryptoDmaEnvelope(PreimageBuf, 0, preLen, DigestBuf, 0, 32).Encode());
                Assert.True(shaDma.Succeeded);

                // 2. For every included custodian signature entry, stage Ed25519 verify input on-chip
                //    and execute real hardware CryptoEdgeActor.Ed25519Verify DMA!
                var sigCount = tokenBytes[128];
                for (byte i = 0; i < sigCount && i < 16; i++)
                {
                    if (132 + ((i + 1) * 69) > tokenBytes.Length)
                    {
                        break;
                    }

                    Sim.GetTile(0).ResetTileGraph();
                    var stageVer = RunTemplateOnTile0(
                        Sim,
                        StageVerifyIdx,
                        [
                            BuildBufferCapArg(Sim, BufferCapTag, HlgcBuf),
                            Sim.GetTile(0).AllocateImmU32Node(i),
                            BuildBufferCapArg(Sim, BufferCapTag, PubkeysBuf),
                            Sim.GetTile(0).AllocateImmU32Node(totalN),
                            BuildBufferCapArg(Sim, BufferCapTag, DigestBuf),
                            BuildBufferCapArg(Sim, BufferCapTag, VerifyInBuf),
                        ]);

                    if (stageVer.Left!.AsU16() == LegalCapOk)
                    {
                        var verInLen = stageVer.Right!.Left!.AsU32();
                        Assert.Equal(128u, verInLen);
                        var verResp = Bus.Send(
                            CryptoCap,
                            CryptoCommandIds.Ed25519Verify,
                            CryptoDispatchMode.DmaBuffers,
                            new CryptoDmaEnvelope(VerifyInBuf, 0, verInLen, VerifyResultsBuf, (uint)(i * 4), 4).Encode());
                        Assert.True(verResp.Succeeded);
                    }
                }
            }

            // 3. Execute final fail-closed VerifyLegalReadCapOnChip on Tile 0!
            Sim.GetTile(0).ResetTileGraph();
            var t0 = Sim.GetTile(0);
            var verOut = RunTemplateOnTile0(
                Sim,
                VerifyTokenIdx,
                [
                    BuildBufferCapArg(Sim, BufferCapTag, HlgcBuf),
                    t0.AllocateImmU32Node((uint)tokenBytes.Length),
                    t0.AllocateImmU32Node(expectedNetId),
                    t0.AllocateImmU32Node(expectedEpoch),
                    t0.AllocateImmU32Node(targetDomainKind),
                    BuildBufferCapArg(Sim, BufferCapTag, AnchorBuf),
                    t0.AllocateImmU32Node(thresholdM),
                    t0.AllocateImmU32Node(totalN),
                    t0.AllocateNum64U64Node(nowTicks),
                    BuildBufferCapArg(Sim, BufferCapTag, VerifyResultsBuf),
                ]);

            return (verOut.Left!.AsU16(), verOut.Right!.AsU8());
        }
    }

    private static HlgcTestFixture CreateFixture(int totalCustodians = 5)
    {
        var container = CompiledHlgcContainer.Value;
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 5_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);
        var crypto = new CryptoEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            secureRandom: CreateEphemeralRng());
        var desc = bus.AttachPeripheral(crypto);
        Assert.True(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, desc.DeviceId).Succeeded);
        var cryptoCap = new CapabilityToken(crypto.ActorId, crypto.Generation, CapPermissions.All, IsCapabilityTagged: true);

        Assert.True(bus.Buffers.TryAllocate(0, 2048, CapPermissions.Read | CapPermissions.Write, 65536, out var hlgcBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var anchorBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 1024, CapPermissions.Read | CapPermissions.Write, 65536, out var pubkeysBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 256, CapPermissions.Read | CapPermissions.Write, 65536, out var preimageBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 65536, out var digestBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 256, CapPermissions.Read | CapPermissions.Write, 65536, out var verifyInBuf, out _));
        Assert.True(bus.Buffers.TryAllocate(0, 128, CapPermissions.Read | CapPermissions.Write, 65536, out var verifyResultsBuf, out _));

        // Dynamically generate ephemeral Ed25519 keypairs via hardware CryptoEdgeActor (ZERO hardcoded keys!).
        var pubs = new byte[totalCustodians][];
        var privs = new byte[totalCustodians][];
        for (var i = 0; i < totalCustodians; i++)
        {
            var kg = bus.Send(cryptoCap, CryptoCommandIds.Ed25519Keygen, CryptoDispatchMode.Inline);
            Assert.True(kg.Succeeded);
            Assert.Equal(64, kg.PayloadBytes.Length);
            pubs[i] = kg.PayloadBytes.Span[..32].ToArray();
            privs[i] = kg.PayloadBytes.Span[32..64].ToArray();
            Assert.True(bus.Buffers.TryWriteComputeBytes(pubkeysBuf, i * 32, pubs[i], out _));
        }

        // Derive non-zero anchor_id, target_principal_id, and warrant_log_commitment dynamically from SHA-256.
        var anchorId = SHA256.HashData(pubs.SelectMany(static p => p).ToArray());
        var targetId = SHA256.HashData("org-persona-target-r905"u8);
        var warrantLog = SHA256.HashData("warrant-transparency-log-entry-001"u8);

        return new HlgcTestFixture
        {
            Sim = sim,
            Bus = bus,
            Crypto = crypto,
            CryptoCap = cryptoCap,
            BufferCapTag = FindStructTagId(container, "BufferCap__Release"),
            StagePreimageIdx = FindTemplate(container, "StagePreimageOnChip"),
            StageVerifyIdx = FindTemplate(container, "StageVerifyInputOnChip"),
            VerifyTokenIdx = FindTemplate(container, "VerifyTokenOnChip"),
            HlgcBuf = hlgcBuf,
            AnchorBuf = anchorBuf,
            PubkeysBuf = pubkeysBuf,
            PreimageBuf = preimageBuf,
            DigestBuf = digestBuf,
            VerifyInBuf = verifyInBuf,
            VerifyResultsBuf = verifyResultsBuf,
            CustodianPubKeys = pubs,
            CustodianPrivKeys = privs,
            AnchorId = anchorId,
            TargetPrincipalId = targetId,
            WarrantLogCommitment = warrantLog,
        };
    }

    [Fact]
    public void LegalCapModule_IsUnprivilegedPureVerdandi_And_RoundTripsHeaderAndSigOnChip()
    {
        var mod = NativeMicrokernelCatalog.KernelModules.Single(
            static m => m.NamespaceName == NativeMicrokernelCatalog.LegalCapNamespace);
        Assert.False(mod.AllowExternLasm);

        var fix = CreateFixture();
        var encIdx = FindTemplate(CompiledHlgcContainer.Value, "EncodeHeaderAndSigOnChip");
        var sigBytes = RandomNumberGenerator.GetBytes(64);
        Assert.True(fix.Bus.Buffers.TryWriteComputeBytes(fix.VerifyInBuf, 0, sigBytes, out _));

        var t0 = fix.Sim.GetTile(0);
        var outVal = RunTemplateOnTile0(
            fix.Sim,
            encIdx,
            [
                BuildBufferCapArg(fix.Sim, fix.BufferCapTag, fix.HlgcBuf),
                BuildBufferCapArg(fix.Sim, fix.BufferCapTag, fix.VerifyInBuf),
                t0.AllocateImmU32Node(ScopeSinglePersona),
                t0.AllocateImmU32Node(0x4852_4D31u),
                t0.AllocateImmU32Node(7u),
                t0.AllocateNum64U64Node(0x1122_3344_5566_7788UL),
                t0.AllocateNum64U64Node(0x8877_6655_4433_2211UL),
                t0.AllocateNum64U64Node(1_000_000UL),
                t0.AllocateNum64U64Node(1_000_000UL + (30UL * TicksPerDay)),
                t0.AllocateNum64U64Node(0xCAFE_1234_5678_9ABCuL),
                t0.AllocateImmU32Node(3u),
                t0.AllocateImmU32Node(0u),
                t0.AllocateImmU32Node(2u),
            ]);

        Assert.Equal(LegalCapOk, outVal.Left!.AsU16());
        Assert.Equal(LegalCapOk, outVal.Right!.Left!.AsU16());
        Assert.Equal(ScopeSinglePersona, outVal.Right.Right!.Left!.AsU8());
        Assert.Equal(LegalCapOk, outVal.Right.Right.Right!.AsU16());

        // Cross-check exact wire header bytes against SPEC-GOV-LEGAL-PROCESS Section 4.3!
        var wire = new byte[132 + 69];
        Assert.True(fix.Bus.Buffers.TryReadComputeBytes(fix.HlgcBuf, 0, wire, out _));
        Assert.Equal("HLGC", Encoding.ASCII.GetString(wire, 0, 4));
        Assert.Equal((byte)1, wire[4]);
        Assert.Equal(ScopeSinglePersona, wire[5]);
        Assert.Equal(RequiredFlags, BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(6, 2)));
        Assert.Equal(0x4852_4D31u, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(8, 4)));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(12, 4)));
        Assert.Equal((byte)3, wire[128]);
        Assert.Equal((byte)2, wire[132]); // custodian_index
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(133, 2))); // Ed25519
        Assert.Equal((ushort)64, BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(135, 2)));
        Assert.Equal(sigBytes, wire.AsSpan(137, 64).ToArray());
    }

    [Fact]
    public void Valid_3Of5_And_4Of5_HlgcLegalReadCap_VerifiesEndToEndWithLiveCryptoEdgeActorOnChip()
    {
        var fix = CreateFixture(totalCustodians: 5);
        const uint netId = 0x4852_4D31u;
        const uint netEpoch = 12u;
        const ulong notBefore = 1_000_000_000UL;
        const ulong notAfter = notBefore + MaxWindowTicks; // exact 90-day boundary!

        // 1. Valid 3-of-5 SinglePersona token signed by custodians [0, 2, 4].
        var token3 = fix.BuildSignedHlgcToken(
            scopeKind: ScopeSinglePersona,
            flags: RequiredFlags,
            netId: netId,
            netEpoch: netEpoch,
            anchorId: fix.AnchorId,
            targetPrincipalId: fix.TargetPrincipalId,
            notBefore: notBefore,
            notAfter: notAfter,
            warrantLogCommitment: fix.WarrantLogCommitment,
            custodianIndices: [0, 2, 4]);

        var (st1, ver1) = fix.RunFullHardwareVerifyPipeline(
            token3, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, thresholdM: 3, totalN: 5, nowTicks: notBefore);
        Assert.Equal(LegalCapOk, st1);
        Assert.Equal((byte)3, ver1);
        Assert.True(fix.Crypto.TotalOperations >= 9UL); // keygens + sha256 + signs + 3x Ed25519Verify!

        // Check exact staged preimage byte-for-byte against "HERMJOLL-HLGC-V1\0" || header[0..128]!
        var stagedPre = new byte[145];
        Assert.True(fix.Bus.Buffers.TryReadComputeBytes(fix.PreimageBuf, 0, stagedPre, out _));
        Assert.Equal("HERMJOLL-HLGC-V1\0", Encoding.ASCII.GetString(stagedPre, 0, 17));
        Assert.Equal(token3.AsSpan(0, 128).ToArray(), stagedPre.AsSpan(17, 128).ToArray());

        // 2. Valid 4-of-5 SingleDomain token at exact `notAfter` boundary.
        var token4 = fix.BuildSignedHlgcToken(
            scopeKind: ScopeSingleDomain,
            flags: RequiredFlags,
            netId: netId,
            netEpoch: netEpoch,
            anchorId: fix.AnchorId,
            targetPrincipalId: fix.TargetPrincipalId,
            notBefore: notBefore,
            notAfter: notAfter,
            warrantLogCommitment: fix.WarrantLogCommitment,
            custodianIndices: [0, 1, 3, 4]);

        var (st2, ver2) = fix.RunFullHardwareVerifyPipeline(
            token4, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, thresholdM: 3, totalN: 5, nowTicks: notAfter);
        Assert.Equal(LegalCapOk, st2);
        Assert.Equal((byte)4, ver2);
    }

    [Fact]
    public void All_HlgcLegalReadCap_SecurityNegativeControls_FailClosedOnChip()
    {
        var fix = CreateFixture(totalCustodians: 5);
        const uint netId = 0x4852_4D31u;
        const uint netEpoch = 12u;
        const ulong notBefore = 1_000_000_000UL;
        const ulong notAfter = notBefore + (30UL * TicksPerDay);
        const ulong nowValid = notBefore + (5UL * TicksPerDay);
        var allZero32 = new byte[32];

        // 1. 2-of-5 (< 3 sigs) MUST fail closed with ErrLegalThresholdNotMet (0x8503)!
        var tok2Of5 = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 1]);
        var (st2Of5, _) = fix.RunFullHardwareVerifyPipeline(
            tok2Of5, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid);
        Assert.Equal(ErrLegalThresholdNotMet, st2Of5);

        // 2. 3 copies of the SAME custodian index [0, 0, 0] and partial duplicate [0, 2, 2] MUST fail closed (0x8503)!
        var tokSame3 = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 0, 0]);
        Assert.Equal(
            ErrLegalThresholdNotMet,
            fix.RunFullHardwareVerifyPipeline(tokSame3, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        var tokDup2 = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 2]);
        Assert.Equal(
            ErrLegalThresholdNotMet,
            fix.RunFullHardwareVerifyPipeline(tokDup2, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        // Out-of-order custodian indices [2, 0, 4] MUST fail closed (0x8503)!
        var tokUnordered = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [2, 0, 4]);
        Assert.Equal(
            ErrLegalThresholdNotMet,
            fix.RunFullHardwareVerifyPipeline(tokUnordered, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        // 3. Invalid threshold config (1-of-1, 2-of-3, 2-of-5, 3-of-4) MUST fail closed (0x8503)!
        var validTok = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 4]);
        Assert.Equal(ErrLegalThresholdNotMet, fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 1, 1, nowValid).Status);
        Assert.Equal(ErrLegalThresholdNotMet, fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 2, 3, nowValid).Status);
        Assert.Equal(ErrLegalThresholdNotMet, fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 2, 5, nowValid).Status);
        Assert.Equal(ErrLegalThresholdNotMet, fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 4, nowValid).Status);

        // 4. Personal Domain MUST fail closed with ErrLegalPersonalDomainForbidden (0x8507)!
        Assert.Equal(
            ErrLegalPersonalDomainForbidden,
            fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch, DomainKindPersonal, fix.AnchorId, 3, 5, nowValid).Status);

        // 5. Wildcard target_principal_id == 0 and unsupported scope_kind (0 / 3) -> ErrLegalWildcardForbidden (0x8501)!
        var tokWildZero = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, allZero32,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 4]);
        Assert.Equal(
            ErrLegalWildcardForbidden,
            fix.RunFullHardwareVerifyPipeline(tokWildZero, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        var tokBadScope0 = fix.BuildSignedHlgcToken(
            0, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 4]);
        Assert.Equal(
            ErrLegalWildcardForbidden,
            fix.RunFullHardwareVerifyPipeline(tokBadScope0, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        var tokBadScope3 = fix.BuildSignedHlgcToken(
            3, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 4]);
        Assert.Equal(
            ErrLegalWildcardForbidden,
            fix.RunFullHardwareVerifyPipeline(tokBadScope3, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        // 6. Write / admin / delegatable / missing READ_ONLY flags -> ErrLegalWriteOrDelegateForbidden (0x8502)!
        ushort[] illegalFlags = [0x0000, 0x0001, 0x0002, 0x0007, 0x0013, 0x0023];
        foreach (var badFlag in illegalFlags)
        {
            var tokBadFlag = fix.BuildSignedHlgcToken(
                ScopeSinglePersona, badFlag, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
                notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 4]);
            Assert.Equal(
                ErrLegalWriteOrDelegateForbidden,
                fix.RunFullHardwareVerifyPipeline(tokBadFlag, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);
        }

        // 7. 91-day window, inverted/equal window, not-yet-valid (now < not_before), expired (now > not_after) -> 0x8504!
        var tok91Days = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notBefore + (91UL * TicksPerDay), fix.WarrantLogCommitment, [0, 2, 4]);
        Assert.Equal(
            ErrLegalWindowInvalidOrExpired,
            fix.RunFullHardwareVerifyPipeline(tok91Days, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        var tokInverted = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notAfter, notBefore, fix.WarrantLogCommitment, [0, 2, 4]);
        Assert.Equal(
            ErrLegalWindowInvalidOrExpired,
            fix.RunFullHardwareVerifyPipeline(tokInverted, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        Assert.Equal(
            ErrLegalWindowInvalidOrExpired,
            fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, notBefore - 1UL).Status);

        Assert.Equal(
            ErrLegalWindowInvalidOrExpired,
            fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, notAfter + 1UL).Status);

        // 8. Zero warrant_log_commitment -> ErrLegalMissingTransparencyLog (0x8505)!
        var tokNoLog = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, allZero32, [0, 2, 4]);
        Assert.Equal(
            ErrLegalMissingTransparencyLog,
            fix.RunFullHardwareVerifyPipeline(tokNoLog, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        // 9. Zero network_id / zero network_epoch, wrong network_id, wrong network_epoch, and cross-Domain anchor mismatch -> 0x8506!
        var tokZeroNet = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, 0u, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 4]);
        Assert.Equal(
            ErrLegalAnchorMismatch,
            fix.RunFullHardwareVerifyPipeline(tokZeroNet, 0u, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        var tokZeroEpoch = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, 0u, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 4]);
        Assert.Equal(
            ErrLegalAnchorMismatch,
            fix.RunFullHardwareVerifyPipeline(tokZeroEpoch, netId, 0u, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        Assert.Equal(
            ErrLegalAnchorMismatch,
            fix.RunFullHardwareVerifyPipeline(validTok, netId + 1u, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);
        Assert.Equal(
            ErrLegalAnchorMismatch,
            fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch + 1u, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        var otherDomainAnchor = SHA256.HashData("domain-b-different-anchor"u8);
        Assert.Equal(
            ErrLegalAnchorMismatch,
            fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch, DomainKindOrgHosted, otherDomainAnchor, 3, 5, nowValid).Status);

        // 10. Tampered payload bit (flip 1 bit in target_principal_id AFTER signing) -> live Ed25519Verify fails -> 0x8503!
        var tamperedTok = validTok.ToArray();
        tamperedTok[55] ^= 0x01;
        Assert.Equal(
            ErrLegalThresholdNotMet,
            fix.RunFullHardwareVerifyPipeline(tamperedTok, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        // 11. 4-of-5 token where 1 of the 4 included signatures is forged (wrong custodian key) MUST fail closed (0x8503)!
        var tokOneBadSig = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 1, 2, 4], signWithWrongKeyEntry: 2);
        Assert.Equal(
            ErrLegalThresholdNotMet,
            fix.RunFullHardwareVerifyPipeline(tokOneBadSig, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        // 12. Unsupported sig_alg / out-of-range custodian_index -> ErrLegalThresholdNotMet (0x8503)!
        var badSigAlg = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 4], sigAlg: 99);
        Assert.Equal(
            ErrLegalThresholdNotMet,
            fix.RunFullHardwareVerifyPipeline(badSigAlg, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        var badCustIdx = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 5]);
        Assert.Equal(
            ErrLegalThresholdNotMet,
            fix.RunFullHardwareVerifyPipeline(badCustIdx, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        // 13. Malformed magic / non-zero reserved byte / trailing garbage byte -> ErrLegalMalformedWire (0x8508)!
        var badMagic = validTok.ToArray();
        badMagic[0] ^= 0xFF;
        Assert.Equal(
            ErrLegalMalformedWire,
            fix.RunFullHardwareVerifyPipeline(badMagic, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        var badReserved = fix.BuildSignedHlgcToken(
            ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
            notBefore, notAfter, fix.WarrantLogCommitment, [0, 2, 4], reserved0: 1);
        Assert.Equal(
            ErrLegalMalformedWire,
            fix.RunFullHardwareVerifyPipeline(badReserved, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        var withTrailing = validTok.Concat(new byte[] { 0x00 }).ToArray();
        Assert.Equal(
            ErrLegalMalformedWire,
            fix.RunFullHardwareVerifyPipeline(withTrailing, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

        // 14. Pass-1 Audit #3 defense-in-depth: duplicate custodian pubkeys [K0, K0, K0, K3, K4] (single-custodian forgery!)
        //     and all-zero custodian pubkey slot [K0, K1, K2, 0, K4] MUST fail closed at kernel/legal_cap boundary (0x8503)!
        var savedPub1 = fix.CustodianPubKeys[1].ToArray();
        var savedPub2 = fix.CustodianPubKeys[2].ToArray();
        var savedPub3 = fix.CustodianPubKeys[3].ToArray();
        try
        {
            // Forge 3 signatures using custodian 0's key under indices [0, 1, 2] with PubkeysBuf[0..3] == K0!
            Assert.True(fix.Bus.Buffers.TryWriteComputeBytes(fix.PubkeysBuf, 1 * 32, fix.CustodianPubKeys[0], out _));
            Assert.True(fix.Bus.Buffers.TryWriteComputeBytes(fix.PubkeysBuf, 2 * 32, fix.CustodianPubKeys[0], out _));
            var forgedDupKeyTok = fix.BuildSignedHlgcToken(
                ScopeSinglePersona, RequiredFlags, netId, netEpoch, fix.AnchorId, fix.TargetPrincipalId,
                notBefore, notAfter, fix.WarrantLogCommitment, [0, 1, 2]);
            // Replace entries 1 & 2 signatures with custodian 0's valid signature over the same digest!
            var sig0 = forgedDupKeyTok.AsSpan(132 + 5, 64).ToArray();
            sig0.CopyTo(forgedDupKeyTok.AsSpan(132 + 69 + 5, 64));
            sig0.CopyTo(forgedDupKeyTok.AsSpan(132 + 138 + 5, 64));
            Assert.Equal(
                ErrLegalThresholdNotMet,
                fix.RunFullHardwareVerifyPipeline(forgedDupKeyTok, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);

            // Restore pub1 & pub2, then zero out unused custodian slot 3 -> MUST also fail closed (0x8503)!
            Assert.True(fix.Bus.Buffers.TryWriteComputeBytes(fix.PubkeysBuf, 1 * 32, savedPub1, out _));
            Assert.True(fix.Bus.Buffers.TryWriteComputeBytes(fix.PubkeysBuf, 2 * 32, savedPub2, out _));
            Assert.True(fix.Bus.Buffers.TryWriteComputeBytes(fix.PubkeysBuf, 3 * 32, allZero32, out _));
            Assert.Equal(
                ErrLegalThresholdNotMet,
                fix.RunFullHardwareVerifyPipeline(validTok, netId, netEpoch, DomainKindOrgHosted, fix.AnchorId, 3, 5, nowValid).Status);
        }
        finally
        {
            Assert.True(fix.Bus.Buffers.TryWriteComputeBytes(fix.PubkeysBuf, 1 * 32, savedPub1, out _));
            Assert.True(fix.Bus.Buffers.TryWriteComputeBytes(fix.PubkeysBuf, 2 * 32, savedPub2, out _));
            Assert.True(fix.Bus.Buffers.TryWriteComputeBytes(fix.PubkeysBuf, 3 * 32, savedPub3, out _));
        }
    }

    [Fact]
    public void WarrantAuditLog_ClampsSealingDelayTo90Days_EnforcesSealWindow_AndTracksPostExpiryRotation_OnChip()
    {
        const string driver = """
            import kernel/legal_cap as lc

            func Main yields bool
                let log = lc.NewWarrantAuditLog()
                let not_after = 10_000_000_000u64

                // Negative controls: zero commitment -> 0x8505, zero target -> 0x8501, zero not_after -> 0x8504.
                let (st_zlog, _) = log.RecordWarrantIssuance(
                    c0 = 0u64, c1 = 0u64, c2 = 0u64, c3 = 0u64,
                    target_lo = 1u64, not_after = not_after, requested_sealed_until = not_after)
                let (st_ztarget, _) = log.RecordWarrantIssuance(
                    c0 = 1u64, c1 = 0u64, c2 = 0u64, c3 = 0u64,
                    target_lo = 0u64, not_after = not_after, requested_sealed_until = not_after)
                let (st_zna, _) = log.RecordWarrantIssuance(
                    c0 = 1u64, c1 = 0u64, c2 = 0u64, c3 = 0u64,
                    target_lo = 1u64, not_after = 0u64, requested_sealed_until = 0u64)
                let ok_neg = ((st_zlog == lc.ErrLegalMissingTransparencyLog()) and (st_ztarget == lc.ErrLegalWildcardForbidden())) and (st_zna == lc.ErrLegalWindowInvalidOrExpired())

                // Attempt an excessive 365-day seal delay -> MUST clamp strictly to not_after + 90 days!
                let req_365d = not_after + (365u64 * lc.TicksPerDay())
                let max_90d = not_after + lc.MaxLegalWindowTicks()
                let (st_ok, slot) = log.RecordWarrantIssuance(
                    c0 = 0xAA11_BB22_CC33_DD44u64, c1 = 1u64, c2 = 2u64, c3 = 3u64,
                    target_lo = 0x7777_8888u64, not_after = not_after, requested_sealed_until = req_365d)
                let clamped_ok = (st_ok == lc.LegalCapOk()) and (log.GetSealedUntilTicks(slot_idx = slot) == max_90d)

                // While sealed (max_90d - 1), entry MUST remain hidden!
                let hidden_flag = not log.IsEntryDisclosed(slot_idx = slot, now_ticks = max_90d - 1u64)
                let hidden_cnt = log.DisclosedCount(now_ticks = max_90d - 1u64) == 0u32
                let (vis_before, c_before, t_before, na_before, rot_before) = log.InspectDisclosedEntry(slot_idx = slot, now_ticks = max_90d - 1u64)
                let ok_hidden = ((hidden_flag and hidden_cnt) and ((not vis_before) and (c_before == 0u64))) and ((t_before == 0u64) and ((na_before == 0u64) and (not rot_before)))

                // Post-expiry rotation marking rejects at/before not_after, succeeds after not_after!
                let rot_early = log.MarkPostExpiryRotated(slot_idx = slot, now_ticks = not_after)
                let rot_ok = log.MarkPostExpiryRotated(slot_idx = slot, now_ticks = not_after + 1u64)
                let ok_rot = (rot_early == lc.ErrLegalWindowInvalidOrExpired()) and (rot_ok == lc.LegalCapOk())

                // Once now_ticks >= max_90d, entry is disclosed in System Log with rotated_after_expiry == true!
                let (vis_after, c_after, t_after, na_after, rot_after) = log.InspectDisclosedEntry(slot_idx = slot, now_ticks = max_90d)
                let ok_disclosed = (((log.DisclosedCount(now_ticks = max_90d) == 1u32) and vis_after) and (c_after == 0xAA11_BB22_CC33_DD44u64)) and ((t_after == 0x7777_8888u64) and ((na_after == not_after) and rot_after))

                ret ((ok_neg and clamped_ok) and (ok_hidden and ok_rot)) and ok_disclosed
            end
            """;

        var linked = NativeMicrokernelCatalog.CompileAndLinkWithKernel(driver, "audit_log_driver");
        var container = linked.Container!;
        var val = IsaValidator.Validate(container, new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess);

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 2_000_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        sim.LoadEntry();
        var res = sim.RunParallel(maxSteps: 2_000_000, epochBatchSize: 128);
        Assert.True(res.ReachedNormalForm);
        var entryTpl = container.Templates[(int)container.EntryTemplateIndex!.Value];
        var outVal = entryTpl.RootPortCount >= 2 ? sim.ReadRootValue(1) : res.NormalForm;
        Assert.True(outVal.AsBool());
    }
}
