using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.FlipRelay;
using Hermjoll.Native.BootImage;
using Hermjoll.Native.Tcb;
using Hermjoll.NativeDesktop;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.NativeOsAcceptance.Tests;

/// <summary>
/// Full-stack on-chip acceptance gate for Ring <c>R9-07</c> (Gate 19):
/// integrates all Ring R9 governance specs (<c>SPEC-GOV-STORAGE-ECONOMICS</c> Option A1,
/// <c>SPEC-GOV-LEGAL-PROCESS</c> Option A, <c>SPEC-GOV-PROTOCOL-RESET</c> Option A) into the PQ-signed
/// <c>"HNBI"</c> boot image and verifies them end-to-end on real <c>16x16</c> BSP <see cref="NativeMachineHost"/>
/// silicon with live hardware edge tiles (<see cref="CryptoEdgeActor"/>, <see cref="EntropyEdgeActor"/>,
/// <see cref="DiskEdgeActor"/>, <see cref="NicEdgeActor"/>), real loopback <see cref="UdpEncapBackend"/>,
/// and live <see cref="FlipRelayServer"/> (<c>--network-epoch 2</c>).
/// <para>
/// ZERO hardcoded private keys anywhere: all Steward and Custodian Ed25519 keys are generated ephemerally
/// at test runtime via <see cref="RandomNumberGenerator"/> + <see cref="CryptoEdgeActor"/>.
/// </para>
/// </summary>
[Collection("NativeLoopbackUdp")]
public sealed class R907RingR9GovernanceAcceptanceTests
{
    private const int TrigNicBeacon = 1;
    private const int TrigCheckpointSync = 2;
    private const int TrigNetSendActorMsg = 4;
    private const int TrigVerifyHesnSunset = 11;
    private const int TrigValidateHlarImport = 12;
    private const int TrigEvalR904Governance = 13;
    private const int TrigEvalR905Governance = 14;

    private const int RamFlipPeersOff = 4096;
    private const int FlipPeerSlotStride = 320;
    private const int RamGovAnchorOff = 5632;

    private const uint NetMainnet = NativeOsBootImageBuilder.DefaultNetworkId; // "HMJ1"
    private const ulong TicksPerDay = 86_400_000UL;

    private static readonly DateTimeOffset FixedUtcTimestamp = new(2026, 12, 23, 22, 0, 0, TimeSpan.Zero);

    private static Func<JulianDate> FixedClockSource => static () => JulianDate.FromDateTimeOffset(FixedUtcTimestamp);

    private readonly record struct EphemeralEd25519KeyPair(byte[] PublicKey, byte[] PrivateKey);

    private static EphemeralEd25519KeyPair GenerateEphemeralEd25519KeyPair(CryptoEdgeActor crypto)
    {
        var seed = new byte[32];
        RandomNumberGenerator.Fill(seed);
        var resp = crypto.HandleMessage(new EdgeIoRequest(
            1u,
            0,
            0UL,
            0u,
            CryptoCommandIds.Ed25519Keygen,
            CryptoDispatchMode.Inline,
            seed,
            CapPermissions.Send | CapPermissions.Write));
        Assert.True(resp.Succeeded, $"Ephemeral Ed25519 keygen failed: 0x{resp.ErrorCode:X4}");
        Assert.Equal(64, resp.PayloadBytes.Length);
        return new EphemeralEd25519KeyPair(
            resp.PayloadBytes.Span[0..32].ToArray(),
            resp.PayloadBytes.Span[32..64].ToArray());
    }

    private static EphemeralEd25519KeyPair[] GenerateEphemeralKeySet(int count)
    {
        var crypto = new CryptoEdgeActor(1u, new BufferCapTable());
        var set = new EphemeralEd25519KeyPair[count];
        for (var i = 0; i < count; i++)
        {
            set[i] = GenerateEphemeralEd25519KeyPair(crypto);
        }

        return set;
    }

    private static byte[] SignEd25519WithHardwareActor(CryptoEdgeActor crypto, ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> message)
    {
        var resp = crypto.HandleMessage(new EdgeIoRequest(
            1u,
            0,
            0UL,
            0u,
            CryptoCommandIds.Ed25519Sign,
            CryptoDispatchMode.Inline,
            CryptoWireCodec.EncodeEd25519Sign(privateKey, message),
            CapPermissions.Send | CapPermissions.Write));
        Assert.True(resp.Succeeded, $"Ed25519Sign failed: 0x{resp.ErrorCode:X4}");
        Assert.Equal(64, resp.PayloadBytes.Length);
        return resp.PayloadBytes.ToArray();
    }

    private static uint ReadRamU32(NativeMachineHost host, int offset)
    {
        Span<byte> buf = stackalloc byte[4];
        host.ReadRamBytes(offset, buf);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    private static ulong ReadRamU64(NativeMachineHost host, int offset)
    {
        Span<byte> buf = stackalloc byte[8];
        host.ReadRamBytes(offset, buf);
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }

    private static byte[] ReadRamSlice(NativeMachineHost host, int offset, int length)
    {
        var buf = new byte[length];
        host.ReadRamBytes(offset, buf);
        return buf;
    }

    private static byte[] ReadVaultDmaSlice(NativeMachineHost host, int offset, int length)
    {
        var buf = new byte[length];
        host.ReadVaultDmaBytes(offset, buf);
        return buf;
    }

    private static void TypeAscii(NativeMachineHost host, string text)
    {
        foreach (var ch in text)
        {
            host.InjectKeyEvent((uint)char.ToUpperInvariant(ch), ch, isPressed: true);
        }
    }

    private static void CreatePersonaViaFlowB(NativeMachineHost host, string name, string passphrase)
    {
        TypeAscii(host, name);
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Domain
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Passphrase
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Confirm
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(13u, 0u, isPressed: true); // Enter
        _ = host.StepFrameTick(); // U3 Tick N
        Assert.Equal(3u, ReadRamU32(host, 396));
        _ = host.StepFrameTick(); // U3 Tick N+1
        Assert.Equal(0u, ReadRamU32(host, 396));
        Assert.Equal(0u, ReadRamU32(host, 8)); // Unlocked!
    }

    private static bool TryGetEstablishedPeerSession(
        NativeMachineHost host,
        out int slotIndex,
        out ulong localSessionId,
        out ulong remoteSessionId)
    {
        for (var slot = 0; slot < 4; slot++)
        {
            var off = RamFlipPeersOff + (slot * FlipPeerSlotStride);
            if (ReadRamU32(host, off) == 1u && ReadRamU32(host, off + 4) == 2u)
            {
                slotIndex = slot;
                localSessionId = ReadRamU64(host, off + 24);
                remoteSessionId = ReadRamU64(host, off + 32);
                return true;
            }
        }

        slotIndex = -1;
        localSessionId = 0;
        remoteSessionId = 0;
        return false;
    }

    private static uint ComputeIeeeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        for (var i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        return crc ^ 0xFFFF_FFFFu;
    }

    private static (byte[] HnbiBytes, NativeBootTrustAnchor Anchor) ResignWithCustomAssets(
        BuiltNativeBootImage baseImage,
        ImmutableArray<HnbiAssetPayload> customAssets)
    {
        var signer = NativeBootSigningKeyPair.Generate();
        var bytes = NativeBootImageCodec.BuildSignedBootImage(baseImage.Manifest, baseImage.Bundles, customAssets, signer);
        var anchor = signer.CreateTrustAnchor(lastSealedEpoch: baseImage.Manifest.BootRollbackEpoch);
        return (bytes, anchor);
    }

    private static byte[] BuildR904LedgerRequest(
        uint hostDomainId,
        long initialBalanceUj,
        ulong epochDay,
        uint cp1DomainId,
        bool cp1Trusted,
        ulong cp1KibHours,
        uint cp2DomainId = 0,
        bool cp2Trusted = false,
        ulong cp2RewriteSteps = 0,
        uint extraFlags = 0)
    {
        var req = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(0, 4), 1u); // op = 1 (EnergyLedger)
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(4, 4), hostDomainId);
        BinaryPrimitives.WriteInt64LittleEndian(req.AsSpan(8, 8), initialBalanceUj);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(16, 8), epochDay);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(24, 4), cp1DomainId);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(28, 4), cp1Trusted ? 1u : 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(32, 8), cp1KibHours);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(40, 4), cp2DomainId);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(44, 4), cp2Trusted ? 1u : 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(48, 8), cp2RewriteSteps);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(56, 4), extraFlags);
        return req;
    }

    private static byte[] BuildR904PinRequest(
        uint selfDomainId,
        ulong maxPinnedBytes,
        uint trustedContactDomain,
        uint joinedDomain,
        uint requestedPolicy,
        bool hasMachineAdminCap,
        ulong manifestId,
        uint counterpartyDomainId,
        uint action,
        ulong byteSize,
        ulong expiryTicks)
    {
        var req = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(0, 4), 2u); // op = 2 (PinAdmissionGate)
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(4, 4), selfDomainId);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(8, 8), maxPinnedBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(16, 4), trustedContactDomain);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(20, 4), joinedDomain);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(24, 4), requestedPolicy);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(28, 4), hasMachineAdminCap ? 1u : 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(32, 8), manifestId);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(40, 4), counterpartyDomainId);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(44, 4), action);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(48, 8), byteSize);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(56, 8), expiryTicks);
        return req;
    }

    private static byte[] BuildR905AnchorRegRequest(
        uint domainId,
        byte domainKind,
        byte thresholdM,
        byte totalN,
        ReadOnlySpan<byte> anchorId32,
        ReadOnlySpan<byte> tlogId32,
        byte[][] custodianPubkeys)
    {
        var req = new byte[96 + (custodianPubkeys.Length * 32)];
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(0, 4), 1u); // op = 1 (ComplianceAnchorRegistry)
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(4, 4), domainId);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(8, 4), domainKind);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(12, 4), thresholdM);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(16, 4), totalN);
        anchorId32.CopyTo(req.AsSpan(32, 32));
        tlogId32.CopyTo(req.AsSpan(64, 32));
        for (var i = 0; i < custodianPubkeys.Length; i++)
        {
            custodianPubkeys[i].CopyTo(req.AsSpan(96 + (i * 32), 32));
        }

        return req;
    }

    private static byte[] BuildSignedHlgcToken(
        CryptoEdgeActor crypto,
        byte scopeKind,
        ushort flags,
        uint networkId,
        uint networkEpoch,
        ReadOnlySpan<byte> anchorId32,
        ReadOnlySpan<byte> targetPrincipalId32,
        ulong notBeforeTicks,
        ulong notAfterTicks,
        ReadOnlySpan<byte> warrantLogCommitment32,
        EphemeralEd25519KeyPair[] custodians,
        byte[] signerIndices)
    {
        var hlgc = new byte[132 + (signerIndices.Length * 69)];
        BinaryPrimitives.WriteUInt32LittleEndian(hlgc.AsSpan(0, 4), 0x4347_4C48u); // "HLGC"
        hlgc[4] = 1; // version = 1
        hlgc[5] = scopeKind;
        BinaryPrimitives.WriteUInt16LittleEndian(hlgc.AsSpan(6, 2), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(hlgc.AsSpan(8, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(hlgc.AsSpan(12, 4), networkEpoch);
        anchorId32.CopyTo(hlgc.AsSpan(16, 32));
        targetPrincipalId32.CopyTo(hlgc.AsSpan(48, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(hlgc.AsSpan(80, 8), notBeforeTicks);
        BinaryPrimitives.WriteUInt64LittleEndian(hlgc.AsSpan(88, 8), notAfterTicks);
        warrantLogCommitment32.CopyTo(hlgc.AsSpan(96, 32));
        hlgc[128] = (byte)signerIndices.Length;

        // Canonical 145-byte signing preimage -> SHA-256 -> Ed25519Sign per custodian.
        var preimage = new byte[145];
        Encoding.ASCII.GetBytes("HERMJOLL-HLGC-V1\0").CopyTo(preimage.AsSpan(0, 17));
        hlgc.AsSpan(0, 128).CopyTo(preimage.AsSpan(17, 128));
        var digest = SHA256.HashData(preimage);

        for (var i = 0; i < signerIndices.Length; i++)
        {
            var cIdx = signerIndices[i];
            var sig = SignEd25519WithHardwareActor(crypto, custodians[cIdx].PrivateKey, digest);
            var eOff = 132 + (i * 69);
            hlgc[eOff] = cIdx;
            BinaryPrimitives.WriteUInt16LittleEndian(hlgc.AsSpan(eOff + 1, 2), 1);  // SigAlgEd25519
            BinaryPrimitives.WriteUInt16LittleEndian(hlgc.AsSpan(eOff + 3, 2), 64); // 64-byte signature
            sig.CopyTo(hlgc.AsSpan(eOff + 5, 64));
        }

        return hlgc;
    }

    private static byte[] BuildR905HlgcVerifyRequest(
        byte targetDomainKind,
        byte thresholdM,
        byte totalN,
        ulong nowTicks,
        ReadOnlySpan<byte> expectedAnchorId32,
        EphemeralEd25519KeyPair[] custodians,
        ReadOnlySpan<byte> hlgcBytes,
        uint expectedNetId = 0,
        uint expectedEpoch = 0,
        uint sealDelayDays = 180)
    {
        var pkBytes = totalN * 32;
        var req = new byte[96 + pkBytes + hlgcBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(0, 4), 2u); // op = 2 (HLGC verify)
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(4, 4), targetDomainKind);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(8, 4), thresholdM);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(12, 4), totalN);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(16, 8), nowTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(24, 4), (uint)hlgcBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(28, 4), expectedNetId);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(32, 4), expectedEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(36, 4), sealDelayDays);
        expectedAnchorId32.CopyTo(req.AsSpan(64, 32));
        for (var i = 0; i < totalN; i++)
        {
            custodians[i].PublicKey.CopyTo(req.AsSpan(96 + (i * 32), 32));
        }

        hlgcBytes.CopyTo(req.AsSpan(96 + pkBytes, hlgcBytes.Length));
        return req;
    }

    private static byte[] BuildR905EpochIsolationRequest(
        uint epochLenDays,
        ulong principalIdLo,
        ulong domainIdLo,
        ulong baseJulianDay,
        ulong warrantNotAfterTicks,
        ulong postExpiryNowTicks,
        ReadOnlySpan<byte> plaintext16)
    {
        var req = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(0, 4), 3u); // op = 3 (Epoch isolation + rotation)
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(4, 4), epochLenDays);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(8, 8), principalIdLo);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(16, 8), domainIdLo);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(24, 8), baseJulianDay);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(32, 8), warrantNotAfterTicks);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(40, 8), postExpiryNowTicks);
        plaintext16[..16].CopyTo(req.AsSpan(48, 16));
        return req;
    }

    private static byte[] BuildR905ConsentRequest(
        uint domainId,
        byte domainKind,
        bool hasAnchor,
        byte thresholdM,
        byte totalN,
        ulong anchorHint,
        uint confirmMode)
    {
        var req = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(0, 4), 4u); // op = 4 (UX consent gate)
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(4, 4), domainId);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(8, 4), domainKind);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(12, 4), hasAnchor ? 1u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(16, 4), thresholdM);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(20, 4), totalN);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(24, 8), anchorHint);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(32, 4), confirmMode);
        return req;
    }

    private static byte[] BuildSignedHesnNotice(
        CryptoEdgeActor crypto,
        uint networkId,
        uint oldEpoch,
        uint newEpoch,
        byte severity,
        byte migrationPolicy,
        ulong issuedTicks,
        ulong sunsetTicks,
        ulong minNewHnbiBootEpoch,
        string reasonAscii,
        EphemeralEd25519KeyPair[] stewards,
        byte[] signerIndices)
    {
        var reasonBytes = Encoding.UTF8.GetBytes(reasonAscii);
        var bodyLen = 46 + reasonBytes.Length;
        var total = bodyLen + (signerIndices.Length * 69);
        var hesn = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(hesn.AsSpan(0, 4), 0x4E53_4548u); // "HESN"
        hesn[4] = 1; // version = 1
        hesn[5] = severity;
        hesn[6] = migrationPolicy;
        hesn[7] = (byte)signerIndices.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(hesn.AsSpan(8, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(hesn.AsSpan(12, 4), oldEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(hesn.AsSpan(16, 4), newEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(hesn.AsSpan(20, 8), issuedTicks);
        BinaryPrimitives.WriteUInt64LittleEndian(hesn.AsSpan(28, 8), sunsetTicks);
        BinaryPrimitives.WriteUInt64LittleEndian(hesn.AsSpan(36, 8), minNewHnbiBootEpoch);
        BinaryPrimitives.WriteUInt16LittleEndian(hesn.AsSpan(44, 2), (ushort)reasonBytes.Length);
        reasonBytes.CopyTo(hesn.AsSpan(46, reasonBytes.Length));

        // Canonical signing message: "HERMJOLL-HESN-V1\0" (17B) || body[0..bodyLen].
        var msg = new byte[17 + bodyLen];
        Encoding.ASCII.GetBytes("HERMJOLL-HESN-V1\0").CopyTo(msg.AsSpan(0, 17));
        hesn.AsSpan(0, bodyLen).CopyTo(msg.AsSpan(17, bodyLen));

        for (var i = 0; i < signerIndices.Length; i++)
        {
            var sIdx = signerIndices[i];
            var sig = SignEd25519WithHardwareActor(crypto, stewards[sIdx].PrivateKey, msg);
            var eOff = bodyLen + (i * 69);
            hesn[eOff] = sIdx;
            BinaryPrimitives.WriteUInt16LittleEndian(hesn.AsSpan(eOff + 1, 2), 1);  // SigAlgEd25519
            BinaryPrimitives.WriteUInt16LittleEndian(hesn.AsSpan(eOff + 3, 2), 64); // 64B sig
            sig.CopyTo(hesn.AsSpan(eOff + 5, 64));
        }

        return hesn;
    }

    private static byte[] BuildHlarArchive(
        uint networkId,
        uint sourceEpoch,
        uint targetEpoch,
        ulong exportedTicks,
        IReadOnlyList<(byte[] ContentHash32, byte HjobKind, byte EntryClass, uint ByteLen)> entries)
    {
        var payloadLen = 32 + (entries.Count * 48);
        var buf = new byte[payloadLen + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x5241_4C48u); // "HLAR"
        buf[4] = 1; // version = 1
        buf[5] = 0; // flags = 0
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), (ushort)entries.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), sourceEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), targetEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(20, 8), exportedTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), 0u);

        for (var i = 0; i < entries.Count; i++)
        {
            var (hash32, kind, cls, len) = entries[i];
            var off = 32 + (i * 48);
            hash32.CopyTo(buf.AsSpan(off, 32));
            buf[off + 32] = kind;
            buf[off + 33] = cls;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 34, 2), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 36, 4), len);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 40, 8), 0UL);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(payloadLen, 4), ComputeIeeeCrc32(buf.AsSpan(0, payloadLen)));
        return buf;
    }

    private static byte[] BuildLegacyHdp2BeaconBytes(ReadOnlySpan<byte> nodeId, ulong bootCount, ushort udpPort, ulong hwAddr)
    {
        var buf = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x3250_4448u); // "HDP2"
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 2u | ((uint)udpPort << 16));
        nodeId.CopyTo(buf.AsSpan(8, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), bootCount);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 1u);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(52, 8), hwAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(60, 4), ComputeIeeeCrc32(buf.AsSpan(0, 60)));
        return buf;
    }

    private static byte[] BuildHdp3BeaconBytes(
        uint networkId,
        uint networkEpoch,
        ushort minProtoVer,
        ushort maxProtoVer,
        ReadOnlySpan<byte> nodeId,
        ulong bootCount,
        ushort udpPort,
        ushort flags,
        ulong hwAddr)
    {
        var buf = new byte[72];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x3350_4448u); // "HDP3"
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), minProtoVer);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), maxProtoVer);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), networkEpoch);
        nodeId.CopyTo(buf.AsSpan(16, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(48, 8), bootCount);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(56, 2), udpPort);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(58, 2), flags);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(60, 8), hwAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(68, 4), ComputeIeeeCrc32(buf.AsSpan(0, 68)));
        return buf;
    }

    private static byte[] BuildVersionAdvisoryWireFrame(
        uint responderNetworkId,
        uint responderNetworkEpoch,
        ushort responderMinVer,
        ushort responderMaxVer,
        ushort reasonCode,
        ushort flags = 0,
        ReadOnlySpan<byte> sunsetNoticeHash = default)
    {
        var buf = new byte[88];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x0801_4648u); // HF v1 PktVersionAdvisory (0x08)
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 0x0008_0008u); // UNDERLAY_L2, hop=8
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(24, 2), 56);          // payload_len = 56
        buf[26] = 0xAA;
        buf[27] = 0xBB;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), responderNetworkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), responderNetworkEpoch);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(40, 2), responderMinVer);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(42, 2), responderMaxVer);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(44, 2), reasonCode);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(46, 2), flags);
        if (sunsetNoticeHash.Length == 32)
        {
            sunsetNoticeHash.CopyTo(buf.AsSpan(48, 32));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(84, 4), ComputeIeeeCrc32(buf.AsSpan(32, 52)));
        return buf;
    }

    private static byte[] BuildSignedRawClientHello(
        CryptoEdgeActor crypto,
        ReadOnlySpan<byte> edPub,
        ReadOnlySpan<byte> edPriv,
        ReadOnlySpan<byte> nodeId,
        uint networkId,
        uint networkEpoch,
        ulong sid,
        ulong bootEpoch)
    {
        var pkt = new byte[256];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), 0x0101_4648u); // HF v1 PktHandshakeInit
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4, 4), 0x0008_0008u); // UNDERLAY_L2, hop=8
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(24, 2), 224);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(32, 2), 1);  // SuitePqHybridChaCha
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(34, 2), 3);  // SigAlgHybrid
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(36, 2), 32); // x25519_len
        BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(40, 8), sid);
        BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(48, 8), bootEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(56, 8), 1000UL);
        nodeId.CopyTo(pkt.AsSpan(64, 32));

        var tagPreimage = new byte[62];
        Encoding.ASCII.GetBytes("HERMJOLL-FLIP-INIT-V1\0").CopyTo(tagPreimage.AsSpan(0, 22));
        BinaryPrimitives.WriteUInt32LittleEndian(tagPreimage.AsSpan(22, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(tagPreimage.AsSpan(26, 4), networkEpoch);
        nodeId.CopyTo(tagPreimage.AsSpan(30, 32));
        SHA256.HashData(tagPreimage).CopyTo(pkt.AsSpan(96, 32));

        for (var i = 0; i < 32; i++)
        {
            pkt[128 + i] = (byte)(0x31 + i);
        }

        edPub.CopyTo(pkt.AsSpan(160, 32));
        var sig = SignEd25519WithHardwareActor(crypto, edPriv, pkt.AsSpan(0, 192));
        sig.CopyTo(pkt.AsSpan(192, 64));
        return pkt;
    }

    // =========================================================================
    // GATE 19A: Signed "HGOV" Anchor + Negative Controls + Option A1 Unified
    //           Storage/Compute Diminishing Economics + Trust-Scoped Pinning
    //           on 16x16 (256-tile) ChipSimulator
    // =========================================================================
    [Fact]
    public void R9_07_Gate19A_SignedHgovAnchor_AntiAbuseStorageCompute_And_TrustScopedPinning_On16x16Chip()
    {
        // 1. Builder API validation negative controls (reject networkId=0, networkEpoch=0, duplicate/zero steward pubkeys).
        var stewards = GenerateEphemeralKeySet(5);
        var stewardPubs = stewards.Select(static k => (ReadOnlyMemory<byte>)k.PublicKey).ToArray();

        Assert.Throws<ArgumentOutOfRangeException>(() => NativeOsBootImageBuilder.EncodeGovernanceAnchorAsset(networkId: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeOsBootImageBuilder.EncodeGovernanceAnchorAsset(networkEpoch: 0));
        Assert.Throws<ArgumentException>(() => NativeOsBootImageBuilder.EncodeGovernanceAnchorAsset(
            stewardEd25519PublicKeys: [stewardPubs[0], stewardPubs[0], stewardPubs[2], stewardPubs[3], stewardPubs[4]]));
        Assert.Throws<ArgumentException>(() => NativeOsBootImageBuilder.EncodeGovernanceAnchorAsset(
            stewardEd25519PublicKeys: [new byte[32], stewardPubs[1], stewardPubs[2], stewardPubs[3], stewardPubs[4]]));

        // ParseStewardPublicKeys round-trip & negative controls (strictly 160B PUBLIC keys only!).
        var raw160 = new byte[160];
        for (var i = 0; i < 5; i++)
        {
            stewards[i].PublicKey.CopyTo(raw160.AsSpan(i * 32, 32));
        }

        var parsedPubs = NativeOsBootImageBuilder.ParseStewardPublicKeys(raw160);
        Assert.Equal(5, parsedPubs.Length);
        Assert.Throws<ArgumentException>(() => NativeOsBootImageBuilder.ParseStewardPublicKeys(raw160.AsSpan(0, 159)));

        // 2. Build real PQ-signed "HNBI" with provisioned 5x32B ephemeral Steward PUBLIC keys in "HGOV" (HMJ1, Epoch 1).
        var signedImage = NativeOsBootImageBuilder.BuildSignedImage(
            signingKey: null,
            bootRollbackEpoch: 1,
            networkId: NetMainnet,
            networkEpoch: 1u,
            stewardEd25519PublicKeys: stewardPubs);

        // 3. Boot 16x16 (256-tile) NativeMachineHost and verify BootRom "HGOV" loaded & verified cleanly!
        using (var host = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.HighScale,
            DeterministicEntropySeed: 0x0907_190A_0001_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360)))
        {
            Assert.Equal(256, host.Chip.TileCount);
            var boot = host.BootFromSignedImage(signedImage.SignedHnbiBytes.Span, signedImage.TrustAnchor);
            Assert.True(boot.Succeeded, boot.ErrorReason);

            Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 0));   // gov_valid == 1
            Assert.Equal(NetMainnet, ReadRamU32(host, RamGovAnchorOff + 4));
            Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 8));   // network_epoch == 1
            Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 12));  // min_proto_ver == 1
            Assert.Equal(2u, ReadRamU32(host, RamGovAnchorOff + 16));  // max_proto_ver == 2
            Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 20));  // has_steward_pubkeys == 1
            Assert.True(ReadRamU32(host, RamGovAnchorOff + 24) > 0u);  // steward_pubkeys_bootrom_off valid
            Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 320)); // pin_policy_mode == ContactsAndDomainsOnly (1)!

            // Negative Control (Locked Gate): while vault_locked == true, TrigValidateHlarImport, TrigEvalR904Governance,
            // and TrigEvalR905Governance MUST all be strictly ignored (zero state mutation in RamGovAnchorOff + 328..335 & +432..463)!
            Assert.Equal(1u, ReadRamU32(host, 8)); // Vault locked at cold boot
            var lockedDocHash = SHA256.HashData(Encoding.UTF8.GetBytes("locked-hlar-negative"));
            var lockedHlar = BuildHlarArchive(NetMainnet, 1u, 1u, 1000UL, [(lockedDocHash, 1, 1, 128u)]);
            host.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 2UL, auxPayload: lockedHlar);
            _ = host.StepFrameTick();
            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(100u, 0L, 20261223UL, cp1DomainId: 100u, cp1Trusted: true, cp1KibHours: 10_000UL));
            _ = host.StepFrameTick();
            host.InjectHardwareSignal(
                TrigEvalR905Governance,
                auxPayload: BuildR905ConsentRequest(20u, domainKind: 2, hasAnchor: true, thresholdM: 3, totalN: 5, anchorHint: 0x1234UL, confirmMode: 0u));
            _ = host.StepFrameTick();
            Assert.All(ReadRamSlice(host, RamGovAnchorOff + 328, 8), static b => Assert.Equal(0, b));
            Assert.All(ReadRamSlice(host, RamGovAnchorOff + 432, 32), static b => Assert.Equal(0, b));

            // Unlock Persona via Flow B and exercise live on-chip R9-04 Option A1 unified storage+compute + PinAdmissionGate!
            CreatePersonaViaFlowB(host, "GovUserA", "r907-gate19a-pass");

            // (a) Single counterparty submitting 100 TiB-day bulk media -> strictly capped at 25% of R_cap (<= 200_000_000 uJ)!
            const ulong hundredTibDayKibHours = 100UL * 1024UL * 1024UL * 1024UL * 24UL;
            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(
                    hostDomainId: 100u,
                    initialBalanceUj: 0L,
                    epochDay: 20261223UL,
                    cp1DomainId: 201u,
                    cp1Trusted: true,
                    cp1KibHours: hundredTibDayKibHours));
            _ = host.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 328));
            var singleCpMinted = ReadRamU32(host, RamGovAnchorOff + 332);
            Assert.Equal(200_000_000u, singleCpMinted); // Exact 25% diversity cap!
            Assert.Equal(1UL, ReadRamU64(host, RamGovAnchorOff + 448)); // CheckConservation() == true!

            // (b) 4 distinct trusted counterparties at huge volume -> asymptotic ceiling <= 800_000_000 uJ (800 J/day)!
            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(
                    hostDomainId: 100u,
                    initialBalanceUj: 0L,
                    epochDay: 20261223UL,
                    cp1DomainId: 201u,
                    cp1Trusted: true,
                    cp1KibHours: hundredTibDayKibHours,
                    extraFlags: 2u));
            _ = host.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 328));
            var fourCpMinted = ReadRamU32(host, RamGovAnchorOff + 332);
            Assert.InRange(fourCpMinted, 799_000_000u, 800_000_000u);
            Assert.Equal(1UL, ReadRamU64(host, RamGovAnchorOff + 448));

            // (c) Path-independence (anti-split invariant): 1 receipt of 80M KiB-h vs 4 split receipts of 20M KiB-h -> EXACT match!
            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(
                    hostDomainId: 100u,
                    initialBalanceUj: 0L,
                    epochDay: 20261223UL,
                    cp1DomainId: 201u,
                    cp1Trusted: true,
                    cp1KibHours: 80_000_000UL,
                    extraFlags: 0u));
            _ = host.StepFrameTick();
            var combinedMinted = ReadRamU32(host, RamGovAnchorOff + 332);
            Assert.True(combinedMinted > 0u && combinedMinted <= 200_000_000u);

            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(
                    hostDomainId: 100u,
                    initialBalanceUj: 0L,
                    epochDay: 20261223UL,
                    cp1DomainId: 201u,
                    cp1Trusted: true,
                    cp1KibHours: 80_000_000UL,
                    extraFlags: 1u));
            _ = host.StepFrameTick();
            var splitMinted = ReadRamU32(host, RamGovAnchorOff + 332);
            Assert.Equal(combinedMinted, splitMinted); // ZERO split arbitrage!
            Assert.Equal(1UL, ReadRamU64(host, RamGovAnchorOff + 448));

            // (d) Unified Storage + Compute sharing the same counterparty 25% cap & 72 kJ reserve ceiling!
            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(
                    hostDomainId: 100u,
                    initialBalanceUj: 71_999_500_000L, // 500 mJ below 72 kJ reserve cap!
                    epochDay: 20261223UL,
                    cp1DomainId: 201u,
                    cp1Trusted: true,
                    cp1KibHours: 1_000_000UL,       // 4 J baseline storage
                    cp2DomainId: 202u,
                    cp2Trusted: true,
                    cp2RewriteSteps: 1_000_000_000UL)); // 5 J baseline compute
            _ = host.StepFrameTick();
            Assert.Equal(0x8322u, ReadRamU32(host, RamGovAnchorOff + 328)); // 2nd receipt hits ErrStorageEpochCapReached!
            Assert.Equal(500_000u, ReadRamU32(host, RamGovAnchorOff + 332)); // Total minted clamped to exact 500_000 uJ!
            Assert.Equal(72_000_000_000UL, ReadRamU64(host, RamGovAnchorOff + 440));
            Assert.Equal(1UL, ReadRamU64(host, RamGovAnchorOff + 448));

            // (e) Self-mining (0x8321) and untrusted counterparty (0x8320) rejected fail-closed!
            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(100u, 0L, 20261223UL, cp1DomainId: 100u, cp1Trusted: true, cp1KibHours: 10_000UL));
            _ = host.StepFrameTick();
            Assert.Equal(0x8321u, ReadRamU32(host, RamGovAnchorOff + 328));
            Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 332));

            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(100u, 0L, 20261223UL, cp1DomainId: 999u, cp1Trusted: false, cp1KibHours: 10_000UL));
            _ = host.StepFrameTick();
            Assert.Equal(0x8320u, ReadRamU32(host, RamGovAnchorOff + 328));
            Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 332));

            // (f) PinAdmissionGate: default ContactsAndDomainsOnly (1) rejects anonymous stranger (0x82D0),
            //     blocks non-admin OpenPublicCache opt-in (0x82D1), admits introduced Contact, and supports zero-penalty UnpinAndEvict!
            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904PinRequest(
                    selfDomainId: 100u, maxPinnedBytes: 1_048_576UL, trustedContactDomain: 201u, joinedDomain: 0u,
                    requestedPolicy: uint.MaxValue, hasMachineAdminCap: false,
                    manifestId: 5001UL, counterpartyDomainId: 999u, action: 0u, byteSize: 65_536UL, expiryTicks: 10_000UL));
            _ = host.StepFrameTick();
            Assert.Equal(0x82D0u, ReadRamU32(host, RamGovAnchorOff + 328)); // ErrPinUntrustedPeer!
            Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 320));      // ContactsAndDomainsOnly!
            Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 332));      // 0 active leases!

            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904PinRequest(
                    selfDomainId: 100u, maxPinnedBytes: 1_048_576UL, trustedContactDomain: 201u, joinedDomain: 0u,
                    requestedPolicy: 2u, hasMachineAdminCap: false,
                    manifestId: 0UL, counterpartyDomainId: 0u, action: 0u, byteSize: 0UL, expiryTicks: 0UL));
            _ = host.StepFrameTick();
            Assert.Equal(0x82D1u, ReadRamU32(host, RamGovAnchorOff + 328)); // ErrPinAdminRequired!
            Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 320));

            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904PinRequest(
                    selfDomainId: 100u, maxPinnedBytes: 1_048_576UL, trustedContactDomain: 201u, joinedDomain: 0u,
                    requestedPolicy: uint.MaxValue, hasMachineAdminCap: false,
                    manifestId: 5002UL, counterpartyDomainId: 201u, action: 1u, byteSize: 65_536UL, expiryTicks: 10_000UL));
            _ = host.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 328));          // Admitted + evicted cleanly!
            Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 332));          // 0 active leases post-evict
            Assert.Equal(0UL, ReadRamU64(host, RamGovAnchorOff + 432));         // 0 pinned bytes post-evict
            Assert.Equal(65_536UL, ReadRamU64(host, RamGovAnchorOff + 440));    // exact 65536 B freed!
            Assert.Equal(1UL, ReadRamU64(host, RamGovAnchorOff + 448));         // 1 zero-penalty eviction!

            // (g) Super+L Vault Lock zeroization & re-locked trigger blocking:
            //     First populate both RamGovAnchorOff + 328..335 AND +432..455 with non-zero governance telemetry.
            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(100u, 71_999_500_000L, 20261223UL, cp1DomainId: 201u, cp1Trusted: true, cp1KibHours: 1_000_000UL, cp2DomainId: 202u, cp2Trusted: true, cp2RewriteSteps: 1_000_000_000UL));
            _ = host.StepFrameTick();
            Assert.Contains(ReadRamSlice(host, RamGovAnchorOff + 328, 8), static b => b != 0);
            Assert.Contains(ReadRamSlice(host, RamGovAnchorOff + 432, 32), static b => b != 0);

            // Trigger Super+L Vault Lock -> MUST zeroize RamGovAnchorOff + 328..335 (8 B) & +432..463 (32 B)!
            host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
            _ = host.StepFrameTick();
            Assert.Equal(1u, ReadRamU32(host, 8)); // Relocked!
            Assert.All(ReadRamSlice(host, RamGovAnchorOff + 328, 8), static b => Assert.Equal(0, b));
            Assert.All(ReadRamSlice(host, RamGovAnchorOff + 432, 32), static b => Assert.Equal(0, b));

            // Confirm re-locked state continues blocking TrigValidateHlarImport, TrigEvalR904Governance, TrigEvalR905Governance!
            host.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 2UL, auxPayload: lockedHlar);
            _ = host.StepFrameTick();
            host.InjectHardwareSignal(
                TrigEvalR904Governance,
                auxPayload: BuildR904LedgerRequest(100u, 0L, 20261223UL, cp1DomainId: 100u, cp1Trusted: true, cp1KibHours: 10_000UL));
            _ = host.StepFrameTick();
            host.InjectHardwareSignal(
                TrigEvalR905Governance,
                auxPayload: BuildR905ConsentRequest(20u, domainKind: 2, hasAnchor: true, thresholdM: 3, totalN: 5, anchorHint: 0x1234UL, confirmMode: 0u));
            _ = host.StepFrameTick();
            Assert.All(ReadRamSlice(host, RamGovAnchorOff + 328, 8), static b => Assert.Equal(0, b));
            Assert.All(ReadRamSlice(host, RamGovAnchorOff + 432, 32), static b => Assert.Equal(0, b));
        }

        // 4. Negative Controls on "HGOV" inside validly PQ-signed "HNBI" (ALL MUST fail closed with gov_valid == 0!).
        var baseAssetsWithoutHgov = signedImage.Assets
            .Where(static a => !string.Equals(a.AssetId, NativeOsBootImageBuilder.GovernanceAnchorAssetId, StringComparison.Ordinal))
            .ToImmutableArray();
        var validHgov = signedImage.Assets
            .Single(static a => string.Equals(a.AssetId, NativeOsBootImageBuilder.GovernanceAnchorAssetId, StringComparison.Ordinal))
            .Data.ToArray();

        // (4a) Missing "HGOV" asset -> gov_valid == 0, refuses BOTH "HDP3" beacons AND "HESN" verification!
        var (missingBytes, missingAnchor) = ResignWithCustomAssets(signedImage, baseAssetsWithoutHgov);
        using (var hMissing = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.CompactTest, DeterministicEntropySeed: 0x0907_0401UL, UtcClockSource: FixedClockSource, InitialWidth: 640, InitialHeight: 360)))
        {
            Assert.True(hMissing.BootFromSignedImage(missingBytes, missingAnchor).Succeeded);
            Assert.Equal(0u, ReadRamU32(hMissing, RamGovAnchorOff + 0));   // gov_valid == 0 (fail closed!)
            Assert.Equal(1u, ReadRamU32(hMissing, RamGovAnchorOff + 320)); // Default ContactsAndDomainsOnly still enforced!

            // Unlock and verify gov_valid == 0 refuses BOTH autonomous/explicit "HDP3" beacons AND "HESN" verification!
            CreatePersonaViaFlowB(hMissing, "NoGovUser", "r907-nogov-pass");
            var txFramesBefore = hMissing.Nic.StatsSnapshot.TxFrames;
            hMissing.InjectHardwareSignal(TrigNicBeacon);
            _ = hMissing.StepFrameTick();
            Assert.Equal(0UL, txFramesBefore);
            Assert.Equal(0UL, hMissing.Nic.StatsSnapshot.TxFrames); // Zero HDP3 beacons emitted when gov_valid == 0!

            var cryptoMissing = new CryptoEdgeActor(1u, new BufferCapTable());
            var hesnWhenInvalid = BuildSignedHesnNotice(
                cryptoMissing, NetMainnet, 1u, 2u, severity: 2, migrationPolicy: 2,
                1000UL, 2000UL, 2UL, "Missing HGOV test", stewards, [0, 2, 4]);
            hMissing.InjectHardwareSignal(TrigVerifyHesnSunset, auxPayload: hesnWhenInvalid);
            _ = hMissing.StepFrameTick();
            Assert.Equal(0x8545u, ReadRamU32(hMissing, RamGovAnchorOff + 328));
            Assert.Equal(0u, ReadRamU32(hMissing, RamGovAnchorOff + 40));
        }

        // (4b) Tampered CRC inside "HGOV" -> gov_valid == 0!
        var badCrcHgov = (byte[])validHgov.Clone();
        badCrcHgov[196] ^= 0x01;
        var (badCrcBytes, badCrcAnchor) = ResignWithCustomAssets(
            signedImage,
            baseAssetsWithoutHgov.Add(new HnbiAssetPayload(NativeOsBootImageBuilder.GovernanceAnchorAssetId, badCrcHgov, ContentHash.ComputeSha256(badCrcHgov))));
        using (var hBadCrc = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.CompactTest, DeterministicEntropySeed: 0x0907_0402UL, UtcClockSource: FixedClockSource, InitialWidth: 640, InitialHeight: 360)))
        {
            Assert.True(hBadCrc.BootFromSignedImage(badCrcBytes, badCrcAnchor).Succeeded);
            Assert.Equal(0u, ReadRamU32(hBadCrc, RamGovAnchorOff + 0));
        }

        // (4c) network_epoch == 0 (even with recomputed valid CRC!) -> gov_valid == 0!
        var zeroEpHgov = (byte[])validHgov.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(zeroEpHgov.AsSpan(12, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroEpHgov.AsSpan(196, 4), ComputeIeeeCrc32(zeroEpHgov.AsSpan(0, 196)));
        var (zeroEpBytes, zeroEpAnchor) = ResignWithCustomAssets(
            signedImage,
            baseAssetsWithoutHgov.Add(new HnbiAssetPayload(NativeOsBootImageBuilder.GovernanceAnchorAssetId, zeroEpHgov, ContentHash.ComputeSha256(zeroEpHgov))));
        using (var hZeroEp = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.CompactTest, DeterministicEntropySeed: 0x0907_0403UL, UtcClockSource: FixedClockSource, InitialWidth: 640, InitialHeight: 360)))
        {
            Assert.True(hZeroEp.BootFromSignedImage(zeroEpBytes, zeroEpAnchor).Succeeded);
            Assert.Equal(0u, ReadRamU32(hZeroEp, RamGovAnchorOff + 0));
        }

        // (4d) Duplicate steward public key (even with recomputed valid CRC!) -> gov_valid == 0!
        var dupPkHgov = (byte[])validHgov.Clone();
        dupPkHgov.AsSpan(24, 32).CopyTo(dupPkHgov.AsSpan(56, 32)); // pk[1] = pk[0]!
        BinaryPrimitives.WriteUInt32LittleEndian(dupPkHgov.AsSpan(196, 4), ComputeIeeeCrc32(dupPkHgov.AsSpan(0, 196)));
        var (dupPkBytes, dupPkAnchor) = ResignWithCustomAssets(
            signedImage,
            baseAssetsWithoutHgov.Add(new HnbiAssetPayload(NativeOsBootImageBuilder.GovernanceAnchorAssetId, dupPkHgov, ContentHash.ComputeSha256(dupPkHgov))));
        using (var hDupPk = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.CompactTest, DeterministicEntropySeed: 0x0907_0404UL, UtcClockSource: FixedClockSource, InitialWidth: 640, InitialHeight: 360)))
        {
            Assert.True(hDupPk.BootFromSignedImage(dupPkBytes, dupPkAnchor).Succeeded);
            Assert.Equal(0u, ReadRamU32(hDupPk, RamGovAnchorOff + 0));
        }

        // (4e) Unprovisioned default "HGOV" (stewardEd25519PublicKeys == null): gov_valid == 1, has_steward_pubkeys == 0,
        //      and TrigVerifyHesnSunset MUST fail closed (0x8545) until Steward public keys are provisioned!
        var unprovImage = NativeOsAcceptanceTests.SharedImage;
        using (var hUnprov = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.CompactTest, DeterministicEntropySeed: 0x0907_0405UL, UtcClockSource: FixedClockSource, InitialWidth: 640, InitialHeight: 360)))
        {
            Assert.True(hUnprov.BootFromSignedImage(unprovImage.SignedHnbiBytes.Span, unprovImage.TrustAnchor).Succeeded);
            Assert.Equal(1u, ReadRamU32(hUnprov, RamGovAnchorOff + 0));
            Assert.Equal(0u, ReadRamU32(hUnprov, RamGovAnchorOff + 20)); // has_steward_pubkeys == 0
            var cryptoLocal = new CryptoEdgeActor(1u, new BufferCapTable());
            var hesnAttempt = BuildSignedHesnNotice(
                cryptoLocal, NetMainnet, 1u, 2u, severity: 2, migrationPolicy: 2,
                1000UL, 2000UL, 2UL, "Unprovisioned test", stewards, [0, 2, 4]);
            hUnprov.InjectHardwareSignal(TrigVerifyHesnSunset, auxPayload: hesnAttempt);
            _ = hUnprov.StepFrameTick();
            Assert.Equal(0x8545u, ReadRamU32(hUnprov, RamGovAnchorOff + 328));
            Assert.Equal(0u, ReadRamU32(hUnprov, RamGovAnchorOff + 40));
        }

        // (4f) "HGOV" with flags == 0 AND a non-zero byte inside the 160 B pubkey table (even with recomputed valid CRC!)
        //      -> MUST fail closed at OsColdBoot (gov_valid == 0)!
        var dirtyZeroFlagsHgov = (byte[])validHgov.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(dirtyZeroFlagsHgov.AsSpan(6, 2), 0); // flags = 0
        dirtyZeroFlagsHgov.AsSpan(24, 160).Clear();
        dirtyZeroFlagsHgov[24 + 77] = 0x42; // Non-zero byte in pubkey table when HAS_STEWARD_PUBKEYS == 0!
        BinaryPrimitives.WriteUInt32LittleEndian(dirtyZeroFlagsHgov.AsSpan(196, 4), ComputeIeeeCrc32(dirtyZeroFlagsHgov.AsSpan(0, 196)));
        var (dirtyFlagsBytes, dirtyFlagsAnchor) = ResignWithCustomAssets(
            signedImage,
            baseAssetsWithoutHgov.Add(new HnbiAssetPayload(NativeOsBootImageBuilder.GovernanceAnchorAssetId, dirtyZeroFlagsHgov, ContentHash.ComputeSha256(dirtyZeroFlagsHgov))));
        using (var hDirtyFlags = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.CompactTest, DeterministicEntropySeed: 0x0907_0406UL, UtcClockSource: FixedClockSource, InitialWidth: 640, InitialHeight: 360)))
        {
            Assert.True(hDirtyFlags.BootFromSignedImage(dirtyFlagsBytes, dirtyFlagsAnchor).Succeeded);
            Assert.Equal(0u, ReadRamU32(hDirtyFlags, RamGovAnchorOff + 0));
        }
    }

    // =========================================================================
    // GATE 19B: Option A DomainComplianceAnchor, "HLGC" 3-of-5 Live Ed25519
    //           Verification, 7-Day StorageEpochKey Isolation & Rotation,
    //           and Pre-Join UX Consent Gate on 16x16 (256-tile) ChipSimulator
    // =========================================================================
    [Fact]
    public void R9_07_Gate19B_OptionA_DomainComplianceAnchor_Hlgc3of5_EpochKeyIsolation_And_ConsentGate_On16x16Chip()
    {
        var image = NativeOsAcceptanceTests.SharedImage;
        var crypto = new CryptoEdgeActor(1u, new BufferCapTable());
        var custodians = GenerateEphemeralKeySet(5);
        var custodianPubs = custodians.Select(static c => c.PublicKey).ToArray();

        var anchorId = SHA256.HashData(Encoding.UTF8.GetBytes("acme-corp-compliance-anchor-v1"));
        var tlogId = SHA256.HashData(Encoding.UTF8.GetBytes("acme-corp-warrant-transparency-log-v1"));
        var targetPrincipalId = SHA256.HashData(Encoding.UTF8.GetBytes("acme-employee-persona-42"));
        var warrantCommit = SHA256.HashData(Encoding.UTF8.GetBytes("court-order-2026-12-23-case-907"));

        using var host = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.HighScale,
            DeterministicEntropySeed: 0x0907_190B_0001_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        Assert.Equal(256, host.Chip.TileCount);
        var boot = host.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
        Assert.True(boot.Succeeded, boot.ErrorReason);
        Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 0));
        CreatePersonaViaFlowB(host, "OrgMember", "r907-gate19b-pass");

        // 1. Option A ComplianceAnchorRegistry: Personal Domain rejected (0x8507), 1-of-1 & 2-of-5 rejected (0x8503),
        //    zero transparency_log_id rejected (0x8505), valid 3-of-5 Org Domain accepted (0)!
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905AnchorRegRequest(10u, domainKind: 1, thresholdM: 3, totalN: 5, anchorId, tlogId, custodianPubs));
        _ = host.StepFrameTick();
        Assert.Equal(0x8507u, ReadRamU32(host, RamGovAnchorOff + 328)); // ErrLegalPersonalDomainForbidden!
        Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 332));

        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905AnchorRegRequest(20u, domainKind: 2, thresholdM: 1, totalN: 1, anchorId, tlogId, [custodianPubs[0]]));
        _ = host.StepFrameTick();
        Assert.Equal(0x8503u, ReadRamU32(host, RamGovAnchorOff + 328)); // 1-of-1 FORBIDDEN!

        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905AnchorRegRequest(20u, domainKind: 2, thresholdM: 2, totalN: 5, anchorId, tlogId, custodianPubs));
        _ = host.StepFrameTick();
        Assert.Equal(0x8503u, ReadRamU32(host, RamGovAnchorOff + 328)); // 2-of-5 FORBIDDEN!

        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905AnchorRegRequest(20u, domainKind: 2, thresholdM: 3, totalN: 5, anchorId, new byte[32], custodianPubs));
        _ = host.StepFrameTick();
        Assert.Equal(0x8505u, ReadRamU32(host, RamGovAnchorOff + 328)); // Missing transparency log!

        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905AnchorRegRequest(20u, domainKind: 2, thresholdM: 3, totalN: 5, anchorId, tlogId, custodianPubs));
        _ = host.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 328)); // Valid 3-of-5 Org ComplianceAnchor registered!
        Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 332));

        // 2. Live on-chip "HLGC" v1 LegalReadCap verification with real hardware CryptoEdgeActor SHA-256 + Ed25519Verify!
        const ulong notBefore = 1_000UL * TicksPerDay;
        const ulong notAfter = notBefore + (30UL * TicksPerDay);
        const ulong activeNow = notBefore + (10UL * TicksPerDay);

        var validHlgc = BuildSignedHlgcToken(
            crypto,
            scopeKind: 1,  // SinglePersona
            flags: 0x0003, // READ_ONLY | NON_DELEGATABLE
            networkId: NetMainnet,
            networkEpoch: 1u,
            anchorId32: anchorId,
            targetPrincipalId32: targetPrincipalId,
            notBeforeTicks: notBefore,
            notAfterTicks: notAfter,
            warrantLogCommitment32: warrantCommit,
            custodians: custodians,
            signerIndices: [0, 2, 4]);

        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(
                targetDomainKind: 2,
                thresholdM: 3,
                totalN: 5,
                nowTicks: activeNow,
                expectedAnchorId32: anchorId,
                custodians: custodians,
                hlgcBytes: validHlgc,
                sealDelayDays: 180u));
        _ = host.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 328)); // Verified cleanly on live CryptoEdgeActor!
        Assert.Equal(3u, ReadRamU32(host, RamGovAnchorOff + 332)); // 3 distinct custodians verified!
        // WarrantAuditLog clamps 180-day seal request strictly to <= 90 days post notAfter!
        Assert.Equal(notAfter + (90UL * TicksPerDay), ReadRamU64(host, RamGovAnchorOff + 432));

        // (2a) Negative: Personal Domain rejects even a cryptographically valid HLGC (0x8507)!
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(1, 3, 5, activeNow, anchorId, custodians, validHlgc));
        _ = host.StepFrameTick();
        Assert.Equal(0x8507u, ReadRamU32(host, RamGovAnchorOff + 328));

        // (2b) Negative: Wildcard target_principal_id = 0 rejected (0x8501)!
        var wildcardHlgc = BuildSignedHlgcToken(
            crypto, 1, 0x0003, NetMainnet, 1u, anchorId, new byte[32], notBefore, notAfter, warrantCommit, custodians, [0, 2, 4]);
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(2, 3, 5, activeNow, anchorId, custodians, wildcardHlgc));
        _ = host.StepFrameTick();
        Assert.Equal(0x8501u, ReadRamU32(host, RamGovAnchorOff + 328));

        // (2c) Negative: Write / delegatable flags rejected (0x8502)!
        var writeFlagHlgc = BuildSignedHlgcToken(
            crypto, 1, 0x0007, NetMainnet, 1u, anchorId, targetPrincipalId, notBefore, notAfter, warrantCommit, custodians, [0, 2, 4]);
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(2, 3, 5, activeNow, anchorId, custodians, writeFlagHlgc));
        _ = host.StepFrameTick();
        Assert.Equal(0x8502u, ReadRamU32(host, RamGovAnchorOff + 328));

        // (2d) Negative: Expired clock (notAfter + 1) AND 91-day duration rejected (0x8504)!
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(2, 3, 5, notAfter + 1UL, anchorId, custodians, validHlgc));
        _ = host.StepFrameTick();
        Assert.Equal(0x8504u, ReadRamU32(host, RamGovAnchorOff + 328));

        var tooLongHlgc = BuildSignedHlgcToken(
            crypto, 1, 0x0003, NetMainnet, 1u, anchorId, targetPrincipalId, notBefore, notBefore + (91UL * TicksPerDay), warrantCommit, custodians, [0, 2, 4]);
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(2, 3, 5, activeNow, anchorId, custodians, tooLongHlgc));
        _ = host.StepFrameTick();
        Assert.Equal(0x8504u, ReadRamU32(host, RamGovAnchorOff + 328));

        // (2e) Negative: Duplicate custodian index [0, 0, 2] and 2-of-5 rejected (0x8503)!
        var dupCustHlgc = BuildSignedHlgcToken(
            crypto, 1, 0x0003, NetMainnet, 1u, anchorId, targetPrincipalId, notBefore, notAfter, warrantCommit, custodians, [0, 0, 2]);
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(2, 3, 5, activeNow, anchorId, custodians, dupCustHlgc));
        _ = host.StepFrameTick();
        Assert.Equal(0x8503u, ReadRamU32(host, RamGovAnchorOff + 328));

        var twoOfFiveHlgc = BuildSignedHlgcToken(
            crypto, 1, 0x0003, NetMainnet, 1u, anchorId, targetPrincipalId, notBefore, notAfter, warrantCommit, custodians, [0, 2]);
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(2, 3, 5, activeNow, anchorId, custodians, twoOfFiveHlgc));
        _ = host.StepFrameTick();
        Assert.Equal(0x8503u, ReadRamU32(host, RamGovAnchorOff + 328));

        // (2f) Negative: 1-bit tampered Ed25519 signature fails live hardware CryptoEdgeActor.Ed25519Verify (0x8503)!
        var tamperedSigHlgc = (byte[])validHlgc.Clone();
        tamperedSigHlgc[132 + 69 + 20] ^= 0x01; // Flip 1 bit in custodian #2's 64-byte signature!
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(2, 3, 5, activeNow, anchorId, custodians, tamperedSigHlgc));
        _ = host.StepFrameTick();
        Assert.Equal(0x8503u, ReadRamU32(host, RamGovAnchorOff + 328));
        Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 332));

        // (2g) Negative: Cross-epoch HLGC (Epoch 2 token presented on Epoch 1 node) rejected (0x8506)!
        var epoch2Hlgc = BuildSignedHlgcToken(
            crypto, 1, 0x0003, NetMainnet, 2u, anchorId, targetPrincipalId, notBefore, notAfter, warrantCommit, custodians, [0, 2, 4]);
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905HlgcVerifyRequest(2, 3, 5, activeNow, anchorId, custodians, epoch2Hlgc));
        _ = host.StepFrameTick();
        Assert.Equal(0x8506u, ReadRamU32(host, RamGovAnchorOff + 328));

        // 3. Independent 7-day StorageEpochKey(e) AEAD isolation across e-1 / e / e+1 + ForcePostExpiryEpochRotation
        //    over live EntropyEdgeActor + CryptoEdgeActor, with zero key material remaining in VaultDma!
        var plaintext16 = Encoding.ASCII.GetBytes("HermjollEpochObj");
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905EpochIsolationRequest(
                epochLenDays: 7u,
                principalIdLo: 0x0042_CAFE_0000_0001UL,
                domainIdLo: 0x0020_AC0E_0000_0002UL,
                baseJulianDay: 2_461_400UL,
                warrantNotAfterTicks: notAfter,
                postExpiryNowTicks: notAfter + 100UL,
                plaintext16: plaintext16));
        _ = host.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 328));      // All 6 isolation + rotation checks passed!
        Assert.Equal(2u, ReadRamU32(host, RamGovAnchorOff + 332));      // active_key_gen incremented 1 -> 2!
        Assert.Equal(0x3FUL, ReadRamU64(host, RamGovAnchorOff + 432));  // All 6 isolation check bits set!
        // Confirm ALL epoch keys & scratch in VaultDma[8192..11264] were wiped to zero!
        Assert.All(ReadVaultDmaSlice(host, 8192, 3072), static b => Assert.Equal(0, b));

        // 4. Pre-Join UX Consent Gate (ux/governance_disclosure): fail-closed without explicit user confirmation!
        const ulong acmeAnchorHint = 0xAC0E_5555_1234_9999UL;

        // (4a) Personal Domain with anchor rejected (0x8521)!
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905ConsentRequest(10u, domainKind: 1, hasAnchor: true, thresholdM: 3, totalN: 5, anchorHint: acmeAnchorHint, confirmMode: 2u));
        _ = host.StepFrameTick();
        Assert.Equal(0x8521u, ReadRamU32(host, RamGovAnchorOff + 328));

        // (4b) Org Domain with 3-of-5 anchor WITHOUT confirm -> fail-closed ErrGovConsentRequired (0x8520)!
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905ConsentRequest(20u, domainKind: 2, hasAnchor: true, thresholdM: 3, totalN: 5, anchorHint: acmeAnchorHint, confirmMode: 0u));
        _ = host.StepFrameTick();
        Assert.Equal(0x8520u, ReadRamU32(host, RamGovAnchorOff + 328));
        Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 332));  // Badge remains PersonalPrivateE2E (0)
        Assert.Equal(0UL, ReadRamU64(host, RamGovAnchorOff + 432)); // 0 joined domains

        // (4c) Bait-and-switch mismatched anchor_hint confirm -> fail-closed ErrGovConsentRequired (0x8520)!
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905ConsentRequest(20u, domainKind: 2, hasAnchor: true, thresholdM: 3, totalN: 5, anchorHint: acmeAnchorHint, confirmMode: 1u));
        _ = host.StepFrameTick();
        Assert.Equal(0x8520u, ReadRamU32(host, RamGovAnchorOff + 328));
        Assert.Equal(0UL, ReadRamU64(host, RamGovAnchorOff + 432));

        // (4d) Explicit user confirm matching exact (domain_id, anchor_hint) -> succeeds & displays OrgComplianceAnchored (1)!
        host.InjectHardwareSignal(
            TrigEvalR905Governance,
            auxPayload: BuildR905ConsentRequest(20u, domainKind: 2, hasAnchor: true, thresholdM: 3, totalN: 5, anchorHint: acmeAnchorHint, confirmMode: 2u));
        _ = host.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(host, RamGovAnchorOff + 328));
        Assert.Equal(1u, ReadRamU32(host, RamGovAnchorOff + 332));  // BadgeKindOrgComplianceAnchored (1)!
        Assert.Equal(1UL, ReadRamU64(host, RamGovAnchorOff + 432)); // Joined!
    }

    // =========================================================================
    // GATE 19C: Live Multi-Instance "HDP3", Cross-Epoch Quarantine (Epoch 1 vs 2),
    //           FlipRelayServer --network-epoch 2, 3-of-5 Steward "HESN" Sunset
    //           (Zero Remote Brick), and "HLAR" Selective Local Archive Migration
    // =========================================================================
    [Fact]
    public async Task R9_07_Gate19C_LiveMultiInstance_Hdp3_CrossEpochQuarantine_FlipRelay_StewardHesn_And_HlarMigration()
    {
        var crypto = new CryptoEdgeActor(1u, new BufferCapTable());
        var stewards = GenerateEphemeralKeySet(5);
        var stewardPubs = stewards.Select(static k => (ReadOnlyMemory<byte>)k.PublicKey).ToArray();

        // Build TWO distinct PQ-signed "HNBI" images: Epoch 1 & Epoch 2 (sharing ONLY the 5 ephemeral Steward PUBLIC keys!).
        var epoch1Image = NativeOsBootImageBuilder.BuildSignedImage(
            signingKey: null,
            bootRollbackEpoch: 1,
            networkId: NetMainnet,
            networkEpoch: 1u,
            stewardEd25519PublicKeys: stewardPubs);

        var epoch2Image = NativeOsBootImageBuilder.BuildSignedImage(
            signingKey: null,
            bootRollbackEpoch: 2,
            networkId: NetMainnet,
            networkEpoch: 2u,
            stewardEd25519PublicKeys: stewardPubs);

        // ---------------------------------------------------------------------
        // PART 1: Same-Epoch "HDP3" Discovery & Encrypted PQ-FLIP over Real
        //         Loopback UdpEncapBackend + Legacy "HDP2" Fail-Closed Drop
        // ---------------------------------------------------------------------
        {
            using var udpA = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0), networkId: NetMainnet, networkEpoch: 1u);
            using var udpB = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0), networkId: NetMainnet, networkEpoch: 1u);
            udpA.AddBootstrapEndPoint(udpB.LocalEndPoint);
            udpB.AddBootstrapEndPoint(udpA.LocalEndPoint);

            using var hostA = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                NicBackend: udpA,
                NicHwAddr: 0x0297_0001_0000_0001UL,
                DeterministicEntropySeed: 0x0907_190C_0001_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 640,
                InitialHeight: 360));
            using var hostB = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                NicBackend: udpB,
                NicHwAddr: 0x0297_0001_0000_0002UL,
                DeterministicEntropySeed: 0x0907_190C_0001_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 640,
                InitialHeight: 360));

            Assert.True(hostA.BootFromSignedImage(epoch1Image.SignedHnbiBytes.Span, epoch1Image.TrustAnchor).Succeeded);
            Assert.True(hostB.BootFromSignedImage(epoch1Image.SignedHnbiBytes.Span, epoch1Image.TrustAnchor).Succeeded);
            CreatePersonaViaFlowB(hostA, "AliceE1", "e1-pass-a");
            CreatePersonaViaFlowB(hostB, "BobE1", "e1-pass-b");

            var established = false;
            for (var r = 0; r < 30; r++)
            {
                await Task.Delay(10).ConfigureAwait(true);
                _ = hostA.StepFrameTick();
                await Task.Delay(10).ConfigureAwait(true);
                _ = hostB.StepFrameTick();
                if (TryGetEstablishedPeerSession(hostA, out _, out var la, out var ra)
                    && TryGetEstablishedPeerSession(hostB, out _, out var lb, out var rb)
                    && la != 0 && lb != 0 && la == rb && lb == ra)
                {
                    established = true;
                    break;
                }
            }

            Assert.True(established, "Two same-epoch (Epoch 1) hosts must discover via HDP3 and establish PQ-FLIP over real loopback UDP.");

            // Verify encrypted ActorSend succeeds cleanly across the HDP3-established PQ-FLIP tunnel.
            const ulong payloadWord = 0x5239_3037_4844_5033UL; // "R907HDP3"
            hostA.InjectHardwareSignal(TrigNetSendActorMsg, u64Arg: payloadWord);
            _ = hostA.StepFrameTick();
            for (var r = 0; r < 10; r++)
            {
                await Task.Delay(10).ConfigureAwait(true);
                _ = hostB.StepFrameTick();
                if (ReadRamU32(hostB, 144) >= 1u)
                {
                    break;
                }
            }

            Assert.True(ReadRamU32(hostB, 144) >= 1u);
            Assert.Equal(payloadWord, ReadRamU64(hostB, 152));

            // Negative Control: Inject a legacy 64-byte "HDP2" frame over loopback UDP -> MUST be dropped fail-closed!
            var legacyDropsBefore = ReadRamU32(hostA, RamGovAnchorOff + 324);
            var fakeLegacyNode = SHA256.HashData(Encoding.UTF8.GetBytes("legacy-hdp2-peer"));
            var hdp2Bytes = BuildLegacyHdp2BeaconBytes(fakeLegacyNode, bootCount: 1UL, udpPort: 4318, hwAddr: 0x02DE_AD00_0000_0022UL);
            var hdp2Nic = new byte[NicFrameHeader.ByteSize + hdp2Bytes.Length];
            new NicFrameHeader(hostA.EffectiveNicHwAddr, 0x02DE_AD00_0000_0022UL, NicProtocolTags.LinkDiscovery, (ushort)hdp2Bytes.Length, NicFrameAttributes.None).WriteTo(hdp2Nic);
            hdp2Bytes.CopyTo(hdp2Nic.AsSpan(NicFrameHeader.ByteSize));

            using (var legacySock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                await legacySock.SendAsync(hdp2Nic, hdp2Nic.Length, udpA.LocalEndPoint).ConfigureAwait(true);
            }

            await Task.Delay(30).ConfigureAwait(true);
            _ = hostA.StepFrameTick();
            Assert.Equal(legacyDropsBefore + 1u, ReadRamU32(hostA, RamGovAnchorOff + 324));
            Assert.Equal(1u, ReadRamU32(hostA, 136)); // Peer count did NOT increase!

            // Negative Control (Exact HDP3 framing): 73-byte "HDP3" with 1 trailing unauthenticated byte MUST be rejected!
            var trailingNode = SHA256.HashData(Encoding.UTF8.GetBytes("trailing-byte-hdp3-peer"));
            var hdp3Valid72 = BuildHdp3BeaconBytes(NetMainnet, 1u, 1, 2, trailingNode, bootCount: 1UL, udpPort: 4318, flags: 0, hwAddr: 0x02DE_AD00_0000_0073UL);
            var hdp3TrailNic = new byte[NicFrameHeader.ByteSize + 73];
            new NicFrameHeader(hostA.EffectiveNicHwAddr, 0x02DE_AD00_0000_0073UL, NicProtocolTags.LinkDiscovery, 73, NicFrameAttributes.None).WriteTo(hdp3TrailNic);
            hdp3Valid72.CopyTo(hdp3TrailNic.AsSpan(NicFrameHeader.ByteSize));
            hdp3TrailNic[NicFrameHeader.ByteSize + 72] = 0xFF;
            using (var trailSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                await trailSock.SendAsync(hdp3TrailNic, hdp3TrailNic.Length, udpA.LocalEndPoint).ConfigureAwait(true);
            }

            await Task.Delay(30).ConfigureAwait(true);
            _ = hostA.StepFrameTick();
            Assert.Equal(1u, ReadRamU32(hostA, 136)); // Trailing-byte HDP3 frame was NOT admitted!
        }

        // ---------------------------------------------------------------------
        // PART 2 + 3 + 4: Cross-Epoch Quarantine (Epoch 1 vs Epoch 2) +
        //                 FlipRelayServer (--network-epoch 2) +
        //                 3-of-5 Steward "HESN" Sunset (Zero Remote Brick) +
        //                 "HLAR" Selective Local Archive Migration
        // ---------------------------------------------------------------------
        var e1DiskPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r907-e1-{Guid.NewGuid():N}.hdsk");
        try
        {
            using var relay = new FlipRelayServer(new FlipRelayOptions
            {
                BindAddress = IPAddress.Loopback,
                ListenUdpPort = 0,
                MetricsEndPoint = null,
                NetworkId = NetMainnet,
                NetworkEpoch = 2u, // Relay hard-cut to Epoch 2!
            });
            relay.Start();
            var relayEp = relay.LocalPrimaryEndPoint!;

            using var udpE1 = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0), networkId: NetMainnet, networkEpoch: 1u);
            using var udpE2 = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0), networkId: NetMainnet, networkEpoch: 2u);
            // Direct loopback bootstrap (exercises on-chip HDP3 cross-epoch quarantine & PktVersionAdvisory!)
            udpE1.AddBootstrapEndPoint(udpE2.LocalEndPoint);
            udpE2.AddBootstrapEndPoint(udpE1.LocalEndPoint);

            using var hostE1 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: e1DiskPath,
                DiskBlockCount: 256,
                NicBackend: udpE1,
                NicHwAddr: 0x0297_0002_0000_0001UL,
                DeterministicEntropySeed: 0x0907_190C_0002_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 640,
                InitialHeight: 360));
            using var hostE2 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                NicBackend: udpE2,
                NicHwAddr: 0x0297_0002_0000_0002UL,
                DeterministicEntropySeed: 0x0907_190C_0002_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 640,
                InitialHeight: 360));

            // Also attach BOTH Epoch 1 and Epoch 2 backends to the Epoch 2 FlipRelayServer!
            udpE1.AddRelayEndPoint(relayEp);
            udpE2.AddRelayEndPoint(relayEp);

            Assert.True(hostE1.BootFromSignedImage(epoch1Image.SignedHnbiBytes.Span, epoch1Image.TrustAnchor).Succeeded);
            Assert.True(hostE2.BootFromSignedImage(epoch2Image.SignedHnbiBytes.Span, epoch2Image.TrustAnchor).Succeeded);
            Assert.Equal(1u, ReadRamU32(hostE1, RamGovAnchorOff + 8)); // Epoch 1
            Assert.Equal(2u, ReadRamU32(hostE2, RamGovAnchorOff + 8)); // Epoch 2

            CreatePersonaViaFlowB(hostE1, "AliceQ1", "e1-quarantine-pass");
            CreatePersonaViaFlowB(hostE2, "BobQ2", "e2-quarantine-pass");

            // Wait for Epoch 2 host to register on Epoch 2 relay and Epoch 1 host to receive relay's epoch mismatch advisory.
            Assert.True(SpinWait.SpinUntil(
                () => udpE2.ObservedReflexiveEndPoint is not null
                    && relay.GetMetricsSnapshot().EpochMismatchDropped >= 1
                    && udpE1.EpochMismatchAdvisoriesReceived >= 1,
                TimeSpan.FromSeconds(5)));

            // Pump explicit HDP3 beacons & ticks in both directions across Epoch 1 <-> Epoch 2!
            for (var r = 0; r < 12; r++)
            {
                if (r % 3 == 0)
                {
                    hostE1.InjectHardwareSignal(TrigNicBeacon);
                    hostE2.InjectHardwareSignal(TrigNicBeacon);
                }

                await Task.Delay(15).ConfigureAwait(true);
                _ = hostE1.StepFrameTick();
                await Task.Delay(15).ConfigureAwait(true);
                _ = hostE2.StepFrameTick();
            }

            // Strict Cryptographic Quarantine assertions:
            // ZERO peers inserted, ZERO established sessions on EITHER host!
            Assert.Equal(0u, ReadRamU32(hostE1, 136));
            Assert.Equal(0u, ReadRamU32(hostE1, 140));
            Assert.Equal(0u, ReadRamU32(hostE2, 136));
            Assert.Equal(0u, ReadRamU32(hostE2, 140));

            // Cross-epoch drops & rate-limited PktVersionAdvisory TX + RX verified on-chip!
            Assert.True(ReadRamU32(hostE1, RamGovAnchorOff + 28) >= 1u, "Epoch 1 host must count cross_epoch_drops from Epoch 2 HDP3.");
            Assert.True(ReadRamU32(hostE2, RamGovAnchorOff + 28) >= 1u, "Epoch 2 host must count cross_epoch_drops from Epoch 1 HDP3.");
            Assert.True(ReadRamU32(hostE1, RamGovAnchorOff + 32) >= 1u, "Epoch 1 host must emit rate-limited PktVersionAdvisory.");
            Assert.True(ReadRamU32(hostE2, RamGovAnchorOff + 32) >= 1u, "Epoch 2 host must emit rate-limited PktVersionAdvisory.");
            Assert.True(ReadRamU32(hostE1, RamGovAnchorOff + 36) >= 1u, "Epoch 1 host must receive & validate PktVersionAdvisory from Epoch 2.");
            Assert.True(ReadRamU32(hostE2, RamGovAnchorOff + 36) >= 1u, "Epoch 2 host must receive & validate PktVersionAdvisory from Epoch 1.");

            // Anti-amplification / strict rate-limit suppression: multiple cross-epoch beacons from the same peer within
            // the cooldown window MUST be strictly suppressed (version_advisories_tx < cross_epoch_drops)!
            Assert.True(
                ReadRamU32(hostE2, RamGovAnchorOff + 32) < ReadRamU32(hostE2, RamGovAnchorOff + 28),
                $"Expected strict advisory rate-limit suppression (tx={ReadRamU32(hostE2, RamGovAnchorOff + 32)} < drops={ReadRamU32(hostE2, RamGovAnchorOff + 28)}).");

            // Manual raw Epoch 1 HandshakeInit injected directly to Epoch 2 host MUST ALSO fail closed!
            var e1EdPub = ReadRamSlice(hostE1, 288, 32);
            var e1EdPriv = ReadRamSlice(hostE1, 320, 32);
            var e1NodeId = ReadRamSlice(hostE1, 32, 32);
            var rawInitE1 = BuildSignedRawClientHello(
                crypto, e1EdPub, e1EdPriv, e1NodeId,
                networkId: NetMainnet, networkEpoch: 1u, sid: 0xE101_0001UL, bootEpoch: 1UL << 16);
            var e2DropsBeforeRaw = ReadRamU32(hostE2, RamGovAnchorOff + 28);
            var rawInitNic = new byte[NicFrameHeader.ByteSize + rawInitE1.Length];
            new NicFrameHeader(hostE2.EffectiveNicHwAddr, hostE1.EffectiveNicHwAddr, NicProtocolTags.Flip, (ushort)rawInitE1.Length, NicFrameAttributes.None).WriteTo(rawInitNic);
            rawInitE1.CopyTo(rawInitNic.AsSpan(NicFrameHeader.ByteSize));
            using (var rawSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                await rawSock.SendAsync(rawInitNic, rawInitNic.Length, udpE2.LocalEndPoint).ConfigureAwait(true);
            }

            await Task.Delay(30).ConfigureAwait(true);
            _ = hostE2.StepFrameTick();
            Assert.True(ReadRamU32(hostE2, RamGovAnchorOff + 28) > e2DropsBeforeRaw, "Raw Epoch 1 HandshakeInit must be rejected as cross-epoch on Epoch 2!");
            Assert.Equal(0u, ReadRamU32(hostE2, 136));
            Assert.Equal(0u, ReadRamU32(hostE2, 140));

            // Multi-MAC 16-slot persistence across ticks & fail-closed saturation regression check on hostE2!
            // Slot 0 is already occupied by hostE1; send 6 distinct spoofed Epoch-1 MACs (slots 1..6) across 2 ticks,
            // then repeat slots 4..6 on a subsequent tick (proving slots 4+ persist in RamGovAdvSlotsOff!),
            // then fill slots 7..15 (9 more distinct MACs) and send 2 extra MACs (17th & 18th distinct MACs -> fail-closed!).
            using (var spoofSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                async Task SendSpoofedEpoch1Hdp3BatchAsync(int startIdx, int count)
                {
                    for (var k = 0; k < count; k++)
                    {
                        var idx = startIdx + k;
                        var spoofMac = 0x02AA_0001_0000_0000UL + (ulong)idx;
                        var spoofNode = SHA256.HashData(Encoding.UTF8.GetBytes($"spoof-adv-mac-{idx}"));
                        var hdp3 = BuildHdp3BeaconBytes(NetMainnet, 1u, 1, 2, spoofNode, bootCount: 1UL, udpPort: 4318, flags: 0, hwAddr: spoofMac);
                        var nicFrame = new byte[NicFrameHeader.ByteSize + hdp3.Length];
                        new NicFrameHeader(hostE2.EffectiveNicHwAddr, spoofMac, NicProtocolTags.LinkDiscovery, (ushort)hdp3.Length, NicFrameAttributes.None).WriteTo(nicFrame);
                        hdp3.CopyTo(nicFrame.AsSpan(NicFrameHeader.ByteSize));
                        await spoofSock.SendAsync(nicFrame, nicFrame.Length, udpE2.LocalEndPoint).ConfigureAwait(true);
                    }

                    await Task.Delay(30).ConfigureAwait(true);
                    _ = hostE2.StepFrameTick();
                }

                var dropsBase = ReadRamU32(hostE2, RamGovAnchorOff + 28);
                var advTxBase = ReadRamU32(hostE2, RamGovAnchorOff + 32);

                // Slots 1..6 (2 ticks x 3 frames) -> all 6 emit!
                await SendSpoofedEpoch1Hdp3BatchAsync(1, 3).ConfigureAwait(true);
                await SendSpoofedEpoch1Hdp3BatchAsync(4, 3).ConfigureAwait(true);
                Assert.Equal(dropsBase + 6u, ReadRamU32(hostE2, RamGovAnchorOff + 28));
                Assert.Equal(advTxBase + 6u, ReadRamU32(hostE2, RamGovAnchorOff + 32));

                // Repeat MACs 4, 5, 6 (slots 4, 5, 6) on a new tick -> MUST be strictly suppressed (+0 advisories)!
                await SendSpoofedEpoch1Hdp3BatchAsync(4, 3).ConfigureAwait(true);
                Assert.Equal(dropsBase + 9u, ReadRamU32(hostE2, RamGovAnchorOff + 28));
                Assert.Equal(advTxBase + 6u, ReadRamU32(hostE2, RamGovAnchorOff + 32));

                // Fill remaining slots 7..15 (3 ticks x 3 frames) -> all 9 emit, saturating all 16 table slots!
                await SendSpoofedEpoch1Hdp3BatchAsync(7, 3).ConfigureAwait(true);
                await SendSpoofedEpoch1Hdp3BatchAsync(10, 3).ConfigureAwait(true);
                await SendSpoofedEpoch1Hdp3BatchAsync(13, 3).ConfigureAwait(true);
                Assert.Equal(dropsBase + 18u, ReadRamU32(hostE2, RamGovAnchorOff + 28));
                Assert.Equal(advTxBase + 15u, ReadRamU32(hostE2, RamGovAnchorOff + 32));

                // Send 17th and 18th distinct MACs (16 & 17) -> fail-closed table saturation (+0 advisories)!
                await SendSpoofedEpoch1Hdp3BatchAsync(16, 2).ConfigureAwait(true);
                Assert.Equal(dropsBase + 20u, ReadRamU32(hostE2, RamGovAnchorOff + 28));
                Assert.Equal(advTxBase + 15u, ReadRamU32(hostE2, RamGovAnchorOff + 32));
            }

            // Negative Controls on Inbound PktVersionAdvisory (0x08) RX on hostE1 (HMJ1, Epoch 1, [1, 2]):
            // Self-contradictory advisories MUST NOT increment version_advisories_rx!
            using (var advSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                async Task SendAdvisoryToE1Async(byte[] advWire, ulong srcMac)
                {
                    var nicFrame = new byte[NicFrameHeader.ByteSize + advWire.Length];
                    new NicFrameHeader(hostE1.EffectiveNicHwAddr, srcMac, NicProtocolTags.Flip, (ushort)advWire.Length, NicFrameAttributes.None).WriteTo(nicFrame);
                    advWire.CopyTo(nicFrame.AsSpan(NicFrameHeader.ByteSize));
                    await advSock.SendAsync(nicFrame, nicFrame.Length, udpE1.LocalEndPoint).ConfigureAwait(true);
                    await Task.Delay(30).ConfigureAwait(true);
                    _ = hostE1.StepFrameTick();
                }

                var advRxBefore = ReadRamU32(hostE1, RamGovAnchorOff + 36);

                // (a) Self-contradictory ErrNetworkEpochMismatch (0x8542) claiming matching local (HMJ1, Epoch 1, [1, 2]) -> rejected!
                await SendAdvisoryToE1Async(BuildVersionAdvisoryWireFrame(NetMainnet, 1u, 1, 2, reasonCode: 0x8542), 0x02BB_0001_0000_0001UL).ConfigureAwait(true);
                Assert.Equal(advRxBefore, ReadRamU32(hostE1, RamGovAnchorOff + 36));

                // (b) Self-contradictory ErrProtocolVersionUnsupported (0x8543) claiming overlapping [1, 2] -> rejected!
                await SendAdvisoryToE1Async(BuildVersionAdvisoryWireFrame(NetMainnet, 1u, 1, 2, reasonCode: 0x8543), 0x02BB_0001_0000_0002UL).ConfigureAwait(true);
                Assert.Equal(advRxBefore, ReadRamU32(hostE1, RamGovAnchorOff + 36));

                // (c) Self-contradictory ErrVersionDowngradeDetected (0x8544) claiming disjoint range [3, 4] -> rejected!
                await SendAdvisoryToE1Async(BuildVersionAdvisoryWireFrame(NetMainnet, 1u, 3, 4, reasonCode: 0x8544), 0x02BB_0001_0000_0003UL).ConfigureAwait(true);
                Assert.Equal(advRxBefore, ReadRamU32(hostE1, RamGovAnchorOff + 36));

                // (d) Positive non-vacuity control: consistent ErrNetworkEpochMismatch (0x8542) claiming Epoch 2 -> accepted (+1)!
                await SendAdvisoryToE1Async(BuildVersionAdvisoryWireFrame(NetMainnet, 2u, 1, 2, reasonCode: 0x8542), 0x02BB_0001_0000_0004UL).ConfigureAwait(true);
                Assert.Equal(advRxBefore + 1u, ReadRamU32(hostE1, RamGovAnchorOff + 36));
            }

            // FlipRelayServer (--network-epoch 2) assertions: drops Epoch 1 frames & forwards ZERO cross-epoch bytes!
            var relaySnap = relay.GetMetricsSnapshot();
            Assert.True(relaySnap.EpochMismatchDropped >= 1);
            Assert.True(relaySnap.EpochAdvisoriesSent >= 1);
            Assert.Equal(0L, relaySnap.RelayForwardsHandled);
            Assert.Equal(0L, relaySnap.RelayBroadcastsHandled);
            Assert.Equal(0L, relaySnap.RelayedBytesForwarded);
            Assert.True(udpE1.EpochMismatchAdvisoriesReceived >= 1);

            // -----------------------------------------------------------------
            // PART 3: 3-of-5 Steward "HESN" Sunset Verification & Zero Remote Brick
            // -----------------------------------------------------------------
            const string sunsetReason = "Scheduled Epoch 2 upgrade: export clean local archive";
            const ulong issuedTicks = 10_000_000UL;
            const ulong sunsetTicks = 20_000_000UL;

            // (3a) Negative: 2-of-5 Steward HESN -> MUST fail closed (0x8545)!
            var hesn2of5 = BuildSignedHesnNotice(
                crypto, NetMainnet, 1u, 2u, severity: 2, migrationPolicy: 2,
                issuedTicks, sunsetTicks, minNewHnbiBootEpoch: 2UL, sunsetReason, stewards, [0, 2]);
            hostE1.InjectHardwareSignal(TrigVerifyHesnSunset, auxPayload: hesn2of5);
            _ = hostE1.StepFrameTick();
            Assert.Equal(0x8545u, ReadRamU32(hostE1, RamGovAnchorOff + 328));
            Assert.Equal(0u, ReadRamU32(hostE1, RamGovAnchorOff + 40));

            // (3b) Negative: Duplicate steward index [0, 0, 2] -> MUST fail closed (0x8545)!
            var hesnDup = BuildSignedHesnNotice(
                crypto, NetMainnet, 1u, 2u, severity: 2, migrationPolicy: 2,
                issuedTicks, sunsetTicks, minNewHnbiBootEpoch: 2UL, sunsetReason, stewards, [0, 0, 2]);
            hostE1.InjectHardwareSignal(TrigVerifyHesnSunset, auxPayload: hesnDup);
            _ = hostE1.StepFrameTick();
            Assert.Equal(0x8545u, ReadRamU32(hostE1, RamGovAnchorOff + 328));
            Assert.Equal(0u, ReadRamU32(hostE1, RamGovAnchorOff + 40));

            // (3c) Negative: 1-bit tampered reason byte on 3-of-5 HESN -> MUST fail closed (0x8545)!
            var validHesn = BuildSignedHesnNotice(
                crypto, NetMainnet, 1u, 2u, severity: 2, migrationPolicy: 2,
                issuedTicks, sunsetTicks, minNewHnbiBootEpoch: 2UL, sunsetReason, stewards, [0, 2, 4]);
            var tamperedHesn = (byte[])validHesn.Clone();
            tamperedHesn[50] ^= 0x01;
            hostE1.InjectHardwareSignal(TrigVerifyHesnSunset, auxPayload: tamperedHesn);
            _ = hostE1.StepFrameTick();
            Assert.Equal(0x8545u, ReadRamU32(hostE1, RamGovAnchorOff + 328));
            Assert.Equal(0u, ReadRamU32(hostE1, RamGovAnchorOff + 40));

            // (3d) Positive: Valid 3-of-5 Steward HESN verifies on live CryptoEdgeActor against BootRom "HGOV" pubkeys!
            hostE1.InjectHardwareSignal(TrigVerifyHesnSunset, auxPayload: validHesn);
            _ = hostE1.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(hostE1, RamGovAnchorOff + 328)); // GovOk!
            Assert.Equal(3u, ReadRamU32(hostE1, RamGovAnchorOff + 332)); // 3 verified distinct stewards!
            Assert.Equal(1u, ReadRamU32(hostE1, RamGovAnchorOff + 40));  // sunset_verified == 1
            Assert.Equal(1u, ReadRamU32(hostE1, RamGovAnchorOff + 44));  // sunset_old_epoch == 1
            Assert.Equal(2u, ReadRamU32(hostE1, RamGovAnchorOff + 48));  // sunset_new_epoch == 2
            Assert.Equal(2u, ReadRamU32(hostE1, RamGovAnchorOff + 52));  // SeverityScheduledMigration (2)
            Assert.Equal(2u, ReadRamU32(hostE1, RamGovAnchorOff + 56));  // MigrationSelectiveLocalArchiveAllowed (2)
            var rLen = (int)ReadRamU32(hostE1, RamGovAnchorOff + 60);
            Assert.Equal(sunsetReason.Length, rLen);
            Assert.Equal(sunsetReason, Encoding.UTF8.GetString(ReadRamSlice(hostE1, RamGovAnchorOff + 64, rLen)));
            var sunsetHash = ReadRamSlice(hostE1, RamGovAnchorOff + 336, 32);
            Assert.Contains(sunsetHash, static b => b != 0);

            // Verify subsequent wire "HDP3" beacon emitted by hostE1 sets HAS_SUNSET_NOTICE (bit 0 = 0x0001)!
            using (var sniffer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                var sniffEp = (IPEndPoint)sniffer.Client.LocalEndPoint!;
                udpE1.AddBootstrapEndPoint(sniffEp);
                hostE1.InjectHardwareSignal(TrigNicBeacon);
                _ = hostE1.StepFrameTick();

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var dgram = await sniffer.ReceiveAsync(cts.Token).ConfigureAwait(true);
                Assert.Equal(NicFrameHeader.ByteSize + 72, dgram.Buffer.Length);
                var hdp3Span = dgram.Buffer.AsSpan(NicFrameHeader.ByteSize, 72);
                Assert.Equal(0x3350_4448u, BinaryPrimitives.ReadUInt32LittleEndian(hdp3Span[0..4])); // "HDP3"
                Assert.Equal(NetMainnet, BinaryPrimitives.ReadUInt32LittleEndian(hdp3Span[8..12]));
                Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(hdp3Span[12..16]));
                Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(hdp3Span[58..60])); // Hdp3FlagHasSunsetNotice!
            }

            // ZERO REMOTE BRICK invariant: Epoch 1 local vault remains unlocked & local .hdsk disk remains 100% writable offline!
            Assert.Equal(0u, ReadRamU32(hostE1, 8));   // Still unlocked!
            Assert.Equal(1u, ReadRamU32(hostE1, 352)); // Local persona roster intact!
            var diskWritesBefore = hostE1.Disk.TotalBlocksWritten;
            hostE1.InjectHardwareSignal(TrigCheckpointSync);
            _ = hostE1.StepFrameTick();
            Assert.True(hostE1.Disk.TotalBlocksWritten > diskWritesBefore);
            Assert.True(File.Exists(e1DiskPath) && new FileInfo(e1DiskPath).Length > 0);

            // -----------------------------------------------------------------
            // PART 4: "HLAR" Selective Local Archive Migration (Epoch 1 -> Epoch 2)
            // -----------------------------------------------------------------
            var docHash = SHA256.HashData(Encoding.UTF8.GetBytes("AliceQ1 Epoch 1 journal document"));
            var noteHash = SHA256.HashData(Encoding.UTF8.GetBytes("AliceQ1 Epoch 1 private study note"));
            var codeHash = SHA256.HashData(Encoding.UTF8.GetBytes("func Main yields i32 ret 42 end"));

            var cleanHlar = BuildHlarArchive(
                networkId: NetMainnet,
                sourceEpoch: 1u,
                targetEpoch: 2u,
                exportedTicks: sunsetTicks,
                entries:
                [
                    (docHash, (byte)1, (byte)1, 1024u),  // RawLeaf + LocalDocument
                    (noteHash, (byte)1, (byte)2, 512u),  // RawLeaf + LocalNote
                    (codeHash, (byte)4, (byte)3, 2048u), // CodeBundle + VerdandiCode
                ]);

            hostE2.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 2UL, auxPayload: cleanHlar);
            _ = hostE2.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(hostE2, RamGovAnchorOff + 328));         // Clean import validated!
            Assert.Equal(3u, ReadRamU32(hostE2, RamGovAnchorOff + 332));         // 3 entries imported!
            Assert.Equal(3584UL, ReadRamU64(hostE2, RamGovAnchorOff + 432));     // 1024 + 512 + 2048 bytes!

            // Negative Controls on "HLAR" (Zero Carry-Over of Toxic Old-Epoch State):
            // (4a) EnergyCreditBalance (0x81) -> 0x8548!
            var badBalanceHlar = BuildHlarArchive(NetMainnet, 1u, 2u, sunsetTicks, [(docHash, 1, 0x81, 64u)]);
            hostE2.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 2UL, auxPayload: badBalanceHlar);
            _ = hostE2.StepFrameTick();
            Assert.Equal(0x8548u, ReadRamU32(hostE2, RamGovAnchorOff + 328));
            Assert.Equal(0u, ReadRamU32(hostE2, RamGovAnchorOff + 332));

            // (4b) RemoteCachePin (0x82) -> 0x8548!
            var badPinHlar = BuildHlarArchive(NetMainnet, 1u, 2u, sunsetTicks, [(docHash, 1, 0x82, 64u)]);
            hostE2.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 2UL, auxPayload: badPinHlar);
            _ = hostE2.StepFrameTick();
            Assert.Equal(0x8548u, ReadRamU32(hostE2, RamGovAnchorOff + 328));

            // (4c) OldEpochKey (0x83) -> 0x8548!
            var badKeyHlar = BuildHlarArchive(NetMainnet, 1u, 2u, sunsetTicks, [(docHash, 1, 0x83, 64u)]);
            hostE2.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 2UL, auxPayload: badKeyHlar);
            _ = hostE2.StepFrameTick();
            Assert.Equal(0x8548u, ReadRamU32(hostE2, RamGovAnchorOff + 328));

            // (4d) SignedRootCredential (0x84) -> 0x8548!
            var badCredHlar = BuildHlarArchive(NetMainnet, 1u, 2u, sunsetTicks, [(docHash, 6, 0x84, 64u)]);
            hostE2.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 2UL, auxPayload: badCredHlar);
            _ = hostE2.StepFrameTick();
            Assert.Equal(0x8548u, ReadRamU32(hostE2, RamGovAnchorOff + 328));

            // (4e) Duplicate ContentHash -> 0x8546!
            var dupHashHlar = BuildHlarArchive(NetMainnet, 1u, 2u, sunsetTicks, [(docHash, 1, 1, 128u), (docHash, 1, 2, 128u)]);
            hostE2.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 2UL, auxPayload: dupHashHlar);
            _ = hostE2.StepFrameTick();
            Assert.Equal(0x8546u, ReadRamU32(hostE2, RamGovAnchorOff + 328));

            // (4f) CleanSlateOnly (1) policy rejects archive import (0x8549)!
            hostE2.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 1UL, auxPayload: cleanHlar);
            _ = hostE2.StepFrameTick();
            Assert.Equal(0x8549u, ReadRamU32(hostE2, RamGovAnchorOff + 328));

            // (4g) Wrong target_epoch (Epoch 2 -> Epoch 3 submitted to Epoch 2 host) rejected (0x8547)!
            var wrongEpochHlar = BuildHlarArchive(NetMainnet, 2u, 3u, sunsetTicks, [(docHash, 1, 1, 128u)]);
            hostE2.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 2UL, auxPayload: wrongEpochHlar);
            _ = hostE2.StepFrameTick();
            Assert.Equal(0x8547u, ReadRamU32(hostE2, RamGovAnchorOff + 328));

            // (4h) Out-of-range u64Arg > 255 (0x102 must NOT truncate to 2!) rejected fail-closed (0x8549)!
            hostE2.InjectHardwareSignal(TrigValidateHlarImport, u64Arg: 0x102UL, auxPayload: cleanHlar);
            _ = hostE2.StepFrameTick();
            Assert.Equal(0x8549u, ReadRamU32(hostE2, RamGovAnchorOff + 328));
        }
        finally
        {
            if (File.Exists(e1DiskPath))
            {
                File.Delete(e1DiskPath);
            }
        }
    }
}
