using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Laeradr.Peripherals.Nic;

/// <summary>
/// Underlay UDP relay &amp; NAT-traversal control message kinds (SPEC-NETWORK-IP-PROTOCOL Section 7,
/// SPEC-GOV-PROTOCOL-RESET Section 3.2.B).
/// Strictly hardware/NIC underlay framing carried below <see cref="NicEdgeActor"/>; never contains
/// OS policy, session keys, or plaintext application payloads.
/// </summary>
public enum UdpRelayMessageKind
{
    None = 0,
    Keepalive = 0x01,
    EndpointReport = 0x02,
    EndpointObserve = 0x03,
    PunchCoordinate = 0x04,
    RelayForward = 0x05,
    HolePunchProbe = 0x06,
    EpochMismatchAdvisory = 0x07,
}

/// <summary>
/// Active underlay UDP transport path classification for a remote 64-bit NIC hardware address.
/// </summary>
public enum UdpPeerPathKind
{
    Unknown = 0,
    Direct = 1,
    Relayed = 2,
}

public readonly record struct UdpRelayKeepalive(
    ulong SrcHwAddr,
    uint NetworkId = UdpRelayProtocol.DefaultNetworkId,
    uint NetworkEpoch = UdpRelayProtocol.DefaultNetworkEpoch);

public readonly record struct UdpRelayEndpointObserve(
    ulong SrcHwAddr,
    ulong Nonce,
    uint NetworkId = UdpRelayProtocol.DefaultNetworkId,
    uint NetworkEpoch = UdpRelayProtocol.DefaultNetworkEpoch);

public readonly record struct UdpRelayEndpointReport(
    ulong EchoNonce,
    IPEndPoint ObservedEndPoint,
    uint ActivePeersHint,
    uint NetworkId = UdpRelayProtocol.DefaultNetworkId,
    uint NetworkEpoch = UdpRelayProtocol.DefaultNetworkEpoch);

public readonly record struct UdpRelayPunchRequest(
    ulong SrcHwAddr,
    ulong TargetHwAddr,
    ulong PunchNonce,
    uint NetworkId = UdpRelayProtocol.DefaultNetworkId,
    uint NetworkEpoch = UdpRelayProtocol.DefaultNetworkEpoch);

public readonly record struct UdpRelayPunchInstruction(
    ulong PeerHwAddr,
    ulong RecipientHwAddr,
    ulong PunchNonce,
    IPEndPoint PeerEndPoint,
    uint NetworkId = UdpRelayProtocol.DefaultNetworkId,
    uint NetworkEpoch = UdpRelayProtocol.DefaultNetworkEpoch);

public readonly record struct UdpRelayForwardEnvelope(
    byte HopLimit,
    ulong SrcHwAddr,
    ulong DstHwAddr,
    ReadOnlyMemory<byte> OpaquePayload,
    uint NetworkId = UdpRelayProtocol.DefaultNetworkId,
    uint NetworkEpoch = UdpRelayProtocol.DefaultNetworkEpoch);

public readonly record struct UdpRelayHolePunchProbe(
    ulong SrcHwAddr,
    ulong DstHwAddr,
    ulong PunchNonce,
    bool IsAck,
    uint NetworkId = UdpRelayProtocol.DefaultNetworkId,
    uint NetworkEpoch = UdpRelayProtocol.DefaultNetworkEpoch);

public readonly record struct UdpRelayEpochMismatchAdvisory(
    uint RelayNetworkId,
    uint RelayNetworkEpoch,
    ushort ReasonCode,
    ushort Flags = 0);

/// <summary>
/// Binary wire codec for the <c>"HRLY"</c> v2 epoch-bound UDP NAT-traversal and zero-trust relay underlay envelope.
/// Uses byte 5 = <c>0xFF</c> (setting L2 multicast bit 40 while keeping bytes 0..3 equal to ASCII <c>"HRLY"</c>)
/// so underlay envelopes can never collide with any valid unicast or broadcast <see cref="NicFrameHeader"/>,
/// and binds explicit <c>(NetworkId, NetworkEpoch)</c> coordinates into every frame for strict Flag-Day Epoch Isolation
/// (SPEC-GOV-PROTOCOL-RESET Section 3.1 &amp; 3.2.B).
/// </summary>
public static class UdpRelayProtocol
{
    public const uint Magic = 0x594C_5248U; // ASCII "HRLY" little-endian
    public const byte Version = 2;
    public const byte MulticastSentinel = 0xFF;
    public const byte DefaultHopLimit = 1;

    /// <summary>Normative Mainnet <c>NetworkId</c> (<c>"HMJ1"</c>, SPEC-GOV-PROTOCOL-RESET Section 3.1).</summary>
    public const uint DefaultNetworkId = 0x484D_4A31U;

    /// <summary>Normative Testnet <c>NetworkId</c> (<c>"HMJT"</c>).</summary>
    public const uint TestnetNetworkId = 0x484D_4A54U;

    /// <summary>Normative Local/Private <c>NetworkId</c> (<c>"HMJL"</c>).</summary>
    public const uint LocalNetworkId = 0x484D_4A4CU;

    /// <summary>Initial normative <c>NetworkEpoch</c> (<c>1</c>; <c>0</c> is strictly invalid).</summary>
    public const uint DefaultNetworkEpoch = 1U;

    public const ushort ReasonNetworkIdMismatch = 0x8541;
    public const ushort ReasonNetworkEpochMismatch = 0x8542;
    public const ushort AdvisoryFlagHasSunsetNotice = 0x0001;

    public const int HeaderSize = 8;
    public const int KeepaliveSize = 24;
    public const int EndpointObserveSize = 32;
    public const int EndpointReportSize = 48;
    public const int PunchRequestSize = 44;
    public const int PunchInstructionSize = 64;
    public const int RelayForwardHeaderSize = 36;
    public const int HolePunchProbeSize = 44;

    /// <summary>
    /// 20-byte <see cref="UdpRelayMessageKind.EpochMismatchAdvisory"/> frame — strictly smaller than the smallest
    /// inbound request (<see cref="KeepaliveSize"/> = 24 B) so anti-amplification (&lt; 1x) always holds.
    /// </summary>
    public const int EpochMismatchAdvisorySize = 20;

    public const ushort PunchFlagRequest = 0;
    public const ushort PunchFlagInstruction = 1;

    /// <summary>
    /// Maximum opaque payload carried inside <see cref="UdpRelayMessageKind.RelayForward"/>:
    /// <see cref="NicFrameHeader.ByteSize"/> (24 B) + <see cref="NicConstants.MaxJumboMtu"/> (9000 B).
    /// </summary>
    public const int MaxOpaquePayloadBytes = NicFrameHeader.ByteSize + NicConstants.MaxJumboMtu;

    /// <summary>
    /// Maximum legal UDP datagram size for any <c>"HRLY"</c> v2 packet.
    /// </summary>
    public const int MaxDatagramBytes = RelayForwardHeaderSize + MaxOpaquePayloadBytes;

    public static bool IsValidUnicastHwAddr(ulong hwAddr) =>
        hwAddr != 0
        && hwAddr != NicConstants.BroadcastAddress
        && (hwAddr & NicConstants.MulticastBitMask) == 0;

    public static bool IsValidNetworkDomain(uint networkId, uint networkEpoch) =>
        networkId != 0 && networkEpoch != 0;

    public static bool IsRelayEnvelope(ReadOnlySpan<byte> datagram) =>
        datagram.Length >= HeaderSize
        && BinaryPrimitives.ReadUInt32LittleEndian(datagram) == Magic
        && datagram[4] == Version
        && datagram[5] == MulticastSentinel;

    public static bool TryPeekKind(ReadOnlySpan<byte> datagram, out UdpRelayMessageKind kind, out byte hopLimit)
    {
        if (!IsRelayEnvelope(datagram))
        {
            kind = default;
            hopLimit = 0;
            return false;
        }

        var rawKind = datagram[6];
        if (rawKind is < (byte)UdpRelayMessageKind.Keepalive or > (byte)UdpRelayMessageKind.EpochMismatchAdvisory)
        {
            kind = default;
            hopLimit = 0;
            return false;
        }

        kind = (UdpRelayMessageKind)rawKind;
        hopLimit = datagram[7];
        return true;
    }

    public static byte[] EncodeKeepalive(
        ulong srcHwAddr,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch)
    {
        if (!IsValidUnicastHwAddr(srcHwAddr))
        {
            throw new ArgumentOutOfRangeException(nameof(srcHwAddr), "Source hardware address must be a valid unicast address.");
        }

        ValidateNetworkDomainOrThrow(networkId, networkEpoch);

        var buf = new byte[KeepaliveSize];
        WriteHeader(buf, UdpRelayMessageKind.Keepalive, hopLimit: 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), srcHwAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), networkEpoch);
        return buf;
    }

    public static bool TryDecodeKeepalive(ReadOnlySpan<byte> datagram, out UdpRelayKeepalive keepalive)
    {
        keepalive = default;
        if (datagram.Length != KeepaliveSize
            || !TryPeekKind(datagram, out var kind, out var hop)
            || kind != UdpRelayMessageKind.Keepalive
            || hop != 0)
        {
            return false;
        }

        var src = BinaryPrimitives.ReadUInt64LittleEndian(datagram[8..16]);
        var networkId = BinaryPrimitives.ReadUInt32LittleEndian(datagram[16..20]);
        var networkEpoch = BinaryPrimitives.ReadUInt32LittleEndian(datagram[20..24]);
        if (!IsValidUnicastHwAddr(src) || !IsValidNetworkDomain(networkId, networkEpoch))
        {
            return false;
        }

        keepalive = new UdpRelayKeepalive(src, networkId, networkEpoch);
        return true;
    }

    public static byte[] EncodeEndpointObserve(
        ulong srcHwAddr,
        ulong nonce,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch)
    {
        if (!IsValidUnicastHwAddr(srcHwAddr))
        {
            throw new ArgumentOutOfRangeException(nameof(srcHwAddr), "Source hardware address must be a valid unicast address.");
        }

        ValidateNetworkDomainOrThrow(networkId, networkEpoch);

        var buf = new byte[EndpointObserveSize];
        WriteHeader(buf, UdpRelayMessageKind.EndpointObserve, hopLimit: 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), srcHwAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), nonce);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), networkEpoch);
        return buf;
    }

    public static bool TryDecodeEndpointObserve(ReadOnlySpan<byte> datagram, out UdpRelayEndpointObserve observe)
    {
        observe = default;
        if (datagram.Length != EndpointObserveSize
            || !TryPeekKind(datagram, out var kind, out var hop)
            || kind != UdpRelayMessageKind.EndpointObserve
            || hop != 0)
        {
            return false;
        }

        var src = BinaryPrimitives.ReadUInt64LittleEndian(datagram[8..16]);
        var networkId = BinaryPrimitives.ReadUInt32LittleEndian(datagram[24..28]);
        var networkEpoch = BinaryPrimitives.ReadUInt32LittleEndian(datagram[28..32]);
        if (!IsValidUnicastHwAddr(src) || !IsValidNetworkDomain(networkId, networkEpoch))
        {
            return false;
        }

        var nonce = BinaryPrimitives.ReadUInt64LittleEndian(datagram[16..24]);
        observe = new UdpRelayEndpointObserve(src, nonce, networkId, networkEpoch);
        return true;
    }

    public static byte[] EncodeEndpointReport(
        ulong echoNonce,
        IPEndPoint observedEndPoint,
        uint activePeersHint,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch)
    {
        ArgumentNullException.ThrowIfNull(observedEndPoint);
        ValidateNetworkDomainOrThrow(networkId, networkEpoch);

        var buf = new byte[EndpointReportSize];
        WriteHeader(buf, UdpRelayMessageKind.EndpointReport, hopLimit: 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), echoNonce);
        WriteEndPointFields(observedEndPoint, out var ipVer, out var port, buf.AsSpan(24, 16));
        buf[16] = ipVer;
        buf[17] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), port);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), activePeersHint);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(44, 4), networkEpoch);
        return buf;
    }

    public static bool TryDecodeEndpointReport(ReadOnlySpan<byte> datagram, out UdpRelayEndpointReport report)
    {
        report = default;
        if (datagram.Length != EndpointReportSize
            || !TryPeekKind(datagram, out var kind, out var hop)
            || kind != UdpRelayMessageKind.EndpointReport
            || hop != 0
            || datagram[17] != 0)
        {
            return false;
        }

        var echoNonce = BinaryPrimitives.ReadUInt64LittleEndian(datagram[8..16]);
        var ipVer = datagram[16];
        var port = BinaryPrimitives.ReadUInt16LittleEndian(datagram[18..20]);
        var activePeers = BinaryPrimitives.ReadUInt32LittleEndian(datagram[20..24]);
        var networkId = BinaryPrimitives.ReadUInt32LittleEndian(datagram[40..44]);
        var networkEpoch = BinaryPrimitives.ReadUInt32LittleEndian(datagram[44..48]);
        if (!IsValidNetworkDomain(networkId, networkEpoch)
            || !TryReadEndPointFields(ipVer, port, datagram[24..40], out var observed))
        {
            return false;
        }

        report = new UdpRelayEndpointReport(echoNonce, observed, activePeers, networkId, networkEpoch);
        return true;
    }

    public static byte[] EncodePunchRequest(
        ulong srcHwAddr,
        ulong targetHwAddr,
        ulong punchNonce,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch)
    {
        if (!IsValidUnicastHwAddr(srcHwAddr))
        {
            throw new ArgumentOutOfRangeException(nameof(srcHwAddr), "Source hardware address must be a valid unicast address.");
        }

        if (!IsValidUnicastHwAddr(targetHwAddr) || targetHwAddr == srcHwAddr)
        {
            throw new ArgumentOutOfRangeException(nameof(targetHwAddr), "Target hardware address must be a valid distinct unicast address.");
        }

        ValidateNetworkDomainOrThrow(networkId, networkEpoch);

        var buf = new byte[PunchRequestSize];
        WriteHeader(buf, UdpRelayMessageKind.PunchCoordinate, hopLimit: 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), srcHwAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), targetHwAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), punchNonce);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(32, 2), PunchFlagRequest);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(34, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), networkEpoch);
        return buf;
    }

    public static bool TryDecodePunchRequest(ReadOnlySpan<byte> datagram, out UdpRelayPunchRequest request)
    {
        request = default;
        if (datagram.Length != PunchRequestSize
            || !TryPeekKind(datagram, out var kind, out var hop)
            || kind != UdpRelayMessageKind.PunchCoordinate
            || hop != 0)
        {
            return false;
        }

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(datagram[32..34]);
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(datagram[34..36]);
        if (flags != PunchFlagRequest || reserved != 0)
        {
            return false;
        }

        var src = BinaryPrimitives.ReadUInt64LittleEndian(datagram[8..16]);
        var target = BinaryPrimitives.ReadUInt64LittleEndian(datagram[16..24]);
        var nonce = BinaryPrimitives.ReadUInt64LittleEndian(datagram[24..32]);
        var networkId = BinaryPrimitives.ReadUInt32LittleEndian(datagram[36..40]);
        var networkEpoch = BinaryPrimitives.ReadUInt32LittleEndian(datagram[40..44]);
        if (!IsValidUnicastHwAddr(src) || !IsValidUnicastHwAddr(target) || !IsValidNetworkDomain(networkId, networkEpoch))
        {
            return false;
        }

        request = new UdpRelayPunchRequest(src, target, nonce, networkId, networkEpoch);
        return true;
    }

    public static byte[] EncodePunchInstruction(
        ulong peerHwAddr,
        ulong recipientHwAddr,
        ulong punchNonce,
        IPEndPoint peerEndPoint,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch)
    {
        ArgumentNullException.ThrowIfNull(peerEndPoint);
        if (!IsValidUnicastHwAddr(peerHwAddr))
        {
            throw new ArgumentOutOfRangeException(nameof(peerHwAddr), "Peer hardware address must be a valid unicast address.");
        }

        if (!IsValidUnicastHwAddr(recipientHwAddr) || recipientHwAddr == peerHwAddr)
        {
            throw new ArgumentOutOfRangeException(nameof(recipientHwAddr), "Recipient hardware address must be a valid distinct unicast address.");
        }

        if (punchNonce == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(punchNonce), "Punch nonce must be non-zero.");
        }

        ValidateNetworkDomainOrThrow(networkId, networkEpoch);

        var buf = new byte[PunchInstructionSize];
        WriteHeader(buf, UdpRelayMessageKind.PunchCoordinate, hopLimit: 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), peerHwAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), recipientHwAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), punchNonce);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(32, 2), PunchFlagInstruction);
        WriteEndPointFields(peerEndPoint, out var ipVer, out var port, buf.AsSpan(40, 16));
        buf[34] = ipVer;
        buf[35] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(36, 2), port);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(38, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(56, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(60, 4), networkEpoch);
        return buf;
    }

    public static bool TryDecodePunchInstruction(ReadOnlySpan<byte> datagram, out UdpRelayPunchInstruction instruction)
    {
        instruction = default;
        if (datagram.Length != PunchInstructionSize
            || !TryPeekKind(datagram, out var kind, out var hop)
            || kind != UdpRelayMessageKind.PunchCoordinate
            || hop != 0)
        {
            return false;
        }

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(datagram[32..34]);
        if (flags != PunchFlagInstruction || datagram[35] != 0 || BinaryPrimitives.ReadUInt16LittleEndian(datagram[38..40]) != 0)
        {
            return false;
        }

        var peer = BinaryPrimitives.ReadUInt64LittleEndian(datagram[8..16]);
        var recipient = BinaryPrimitives.ReadUInt64LittleEndian(datagram[16..24]);
        var nonce = BinaryPrimitives.ReadUInt64LittleEndian(datagram[24..32]);
        var networkId = BinaryPrimitives.ReadUInt32LittleEndian(datagram[56..60]);
        var networkEpoch = BinaryPrimitives.ReadUInt32LittleEndian(datagram[60..64]);
        if (!IsValidUnicastHwAddr(peer)
            || !IsValidUnicastHwAddr(recipient)
            || peer == recipient
            || nonce == 0
            || !IsValidNetworkDomain(networkId, networkEpoch))
        {
            return false;
        }

        var ipVer = datagram[34];
        var port = BinaryPrimitives.ReadUInt16LittleEndian(datagram[36..38]);
        if (!TryReadEndPointFields(ipVer, port, datagram[40..56], out var peerEp))
        {
            return false;
        }

        instruction = new UdpRelayPunchInstruction(peer, recipient, nonce, peerEp, networkId, networkEpoch);
        return true;
    }

    public static byte[] EncodeRelayForward(
        byte hopLimit,
        ulong srcHwAddr,
        ulong dstHwAddr,
        ReadOnlySpan<byte> opaquePayload,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch)
    {
        if (!IsValidUnicastHwAddr(srcHwAddr))
        {
            throw new ArgumentOutOfRangeException(nameof(srcHwAddr), "Source hardware address must be a valid unicast address.");
        }

        if (dstHwAddr == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dstHwAddr), "Destination hardware address cannot be zero.");
        }

        if (opaquePayload.IsEmpty || opaquePayload.Length > MaxOpaquePayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(opaquePayload), $"Opaque payload length must be in 1..{MaxOpaquePayloadBytes}.");
        }

        ValidateNetworkDomainOrThrow(networkId, networkEpoch);

        var buf = new byte[RelayForwardHeaderSize + opaquePayload.Length];
        WriteRelayForwardTo(buf, hopLimit, srcHwAddr, dstHwAddr, opaquePayload, networkId, networkEpoch);
        return buf;
    }

    public static int WriteRelayForwardTo(
        Span<byte> destination,
        byte hopLimit,
        ulong srcHwAddr,
        ulong dstHwAddr,
        ReadOnlySpan<byte> opaquePayload,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch)
    {
        ValidateNetworkDomainOrThrow(networkId, networkEpoch);
        var total = RelayForwardHeaderSize + opaquePayload.Length;
        if (destination.Length < total)
        {
            throw new ArgumentException($"Destination buffer requires at least {total} bytes.", nameof(destination));
        }

        WriteHeader(destination, UdpRelayMessageKind.RelayForward, hopLimit);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], srcHwAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..24], dstHwAddr);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[24..26], (ushort)opaquePayload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[26..28], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[28..32], networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[32..36], networkEpoch);
        opaquePayload.CopyTo(destination[RelayForwardHeaderSize..]);
        return total;
    }

    public static bool TryDecodeRelayForward(ReadOnlyMemory<byte> datagram, out UdpRelayForwardEnvelope envelope)
    {
        envelope = default;
        var span = datagram.Span;
        if (span.Length < RelayForwardHeaderSize + 1
            || span.Length > MaxDatagramBytes
            || !TryPeekKind(span, out var kind, out var hop)
            || kind != UdpRelayMessageKind.RelayForward)
        {
            return false;
        }

        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(span[26..28]);
        if (reserved != 0)
        {
            return false;
        }

        var opaqueLen = BinaryPrimitives.ReadUInt16LittleEndian(span[24..26]);
        if (opaqueLen == 0
            || opaqueLen > MaxOpaquePayloadBytes
            || span.Length != RelayForwardHeaderSize + opaqueLen)
        {
            return false;
        }

        var src = BinaryPrimitives.ReadUInt64LittleEndian(span[8..16]);
        var dst = BinaryPrimitives.ReadUInt64LittleEndian(span[16..24]);
        var networkId = BinaryPrimitives.ReadUInt32LittleEndian(span[28..32]);
        var networkEpoch = BinaryPrimitives.ReadUInt32LittleEndian(span[32..36]);
        if (!IsValidUnicastHwAddr(src) || dst == 0 || !IsValidNetworkDomain(networkId, networkEpoch))
        {
            return false;
        }

        envelope = new UdpRelayForwardEnvelope(hop, src, dst, datagram.Slice(RelayForwardHeaderSize, opaqueLen), networkId, networkEpoch);
        return true;
    }

    public static byte[] EncodeHolePunchProbe(
        ulong srcHwAddr,
        ulong dstHwAddr,
        ulong punchNonce,
        bool isAck,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch)
    {
        if (!IsValidUnicastHwAddr(srcHwAddr))
        {
            throw new ArgumentOutOfRangeException(nameof(srcHwAddr), "Source hardware address must be a valid unicast address.");
        }

        if (!IsValidUnicastHwAddr(dstHwAddr) || dstHwAddr == srcHwAddr)
        {
            throw new ArgumentOutOfRangeException(nameof(dstHwAddr), "Destination hardware address must be a valid distinct unicast address.");
        }

        if (punchNonce == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(punchNonce), "Punch nonce must be non-zero.");
        }

        ValidateNetworkDomainOrThrow(networkId, networkEpoch);

        var buf = new byte[HolePunchProbeSize];
        WriteHeader(buf, UdpRelayMessageKind.HolePunchProbe, hopLimit: 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), srcHwAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), dstHwAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), punchNonce);
        buf[32] = isAck ? (byte)1 : (byte)0;
        buf[33] = 0;
        buf[34] = 0;
        buf[35] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), networkEpoch);
        return buf;
    }

    public static bool TryDecodeHolePunchProbe(ReadOnlySpan<byte> datagram, out UdpRelayHolePunchProbe probe)
    {
        probe = default;
        if (datagram.Length != HolePunchProbeSize
            || !TryPeekKind(datagram, out var kind, out var hop)
            || kind != UdpRelayMessageKind.HolePunchProbe
            || hop != 0
            || datagram[32] > 1
            || datagram[33] != 0
            || datagram[34] != 0
            || datagram[35] != 0)
        {
            return false;
        }

        var src = BinaryPrimitives.ReadUInt64LittleEndian(datagram[8..16]);
        var dst = BinaryPrimitives.ReadUInt64LittleEndian(datagram[16..24]);
        var nonce = BinaryPrimitives.ReadUInt64LittleEndian(datagram[24..32]);
        var networkId = BinaryPrimitives.ReadUInt32LittleEndian(datagram[36..40]);
        var networkEpoch = BinaryPrimitives.ReadUInt32LittleEndian(datagram[40..44]);
        if (!IsValidUnicastHwAddr(src)
            || !IsValidUnicastHwAddr(dst)
            || src == dst
            || nonce == 0
            || !IsValidNetworkDomain(networkId, networkEpoch))
        {
            return false;
        }

        probe = new UdpRelayHolePunchProbe(src, dst, nonce, datagram[32] == 1, networkId, networkEpoch);
        return true;
    }

    public static byte[] EncodeEpochMismatchAdvisory(
        uint relayNetworkId,
        uint relayNetworkEpoch,
        ushort reasonCode,
        ushort flags = 0)
    {
        ValidateNetworkDomainOrThrow(relayNetworkId, relayNetworkEpoch);
        if (reasonCode is not (ReasonNetworkIdMismatch or ReasonNetworkEpochMismatch))
        {
            throw new ArgumentOutOfRangeException(nameof(reasonCode), reasonCode, "Advisory reasonCode must be 0x8541 or 0x8542.");
        }

        if ((flags & ~AdvisoryFlagHasSunsetNotice) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(flags), flags, "Unknown advisory flags are disallowed.");
        }

        var buf = new byte[EpochMismatchAdvisorySize];
        WriteHeader(buf, UdpRelayMessageKind.EpochMismatchAdvisory, hopLimit: 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), relayNetworkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), relayNetworkEpoch);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), reasonCode);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), flags);
        return buf;
    }

    public static bool TryDecodeEpochMismatchAdvisory(ReadOnlySpan<byte> datagram, out UdpRelayEpochMismatchAdvisory advisory)
    {
        advisory = default;
        if (datagram.Length != EpochMismatchAdvisorySize
            || !TryPeekKind(datagram, out var kind, out var hop)
            || kind != UdpRelayMessageKind.EpochMismatchAdvisory
            || hop != 0)
        {
            return false;
        }

        var relayNetworkId = BinaryPrimitives.ReadUInt32LittleEndian(datagram[8..12]);
        var relayNetworkEpoch = BinaryPrimitives.ReadUInt32LittleEndian(datagram[12..16]);
        var reasonCode = BinaryPrimitives.ReadUInt16LittleEndian(datagram[16..18]);
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(datagram[18..20]);
        if (!IsValidNetworkDomain(relayNetworkId, relayNetworkEpoch)
            || reasonCode is not (ReasonNetworkIdMismatch or ReasonNetworkEpochMismatch)
            || (flags & ~AdvisoryFlagHasSunsetNotice) != 0)
        {
            return false;
        }

        advisory = new UdpRelayEpochMismatchAdvisory(relayNetworkId, relayNetworkEpoch, reasonCode, flags);
        return true;
    }

    public static uint TryExtractIPv4UInt32(IPEndPoint? endPoint)
    {
        if (endPoint is null)
        {
            return 0;
        }

        var addr = endPoint.Address.IsIPv4MappedToIPv6
            ? endPoint.Address.MapToIPv4()
            : endPoint.Address;
        if (addr.AddressFamily != AddressFamily.InterNetwork)
        {
            return 0;
        }

        Span<byte> v4 = stackalloc byte[4];
        return addr.TryWriteBytes(v4, out var written) && written == 4
            ? BinaryPrimitives.ReadUInt32BigEndian(v4)
            : 0;
    }

    private static void ValidateNetworkDomainOrThrow(uint networkId, uint networkEpoch)
    {
        if (networkId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(networkId), "NetworkId must be non-zero.");
        }

        if (networkEpoch == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(networkEpoch), "NetworkEpoch must be >= 1.");
        }
    }

    private static void WriteHeader(Span<byte> dst, UdpRelayMessageKind kind, byte hopLimit)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], Magic);
        dst[4] = Version;
        dst[5] = MulticastSentinel;
        dst[6] = (byte)kind;
        dst[7] = hopLimit;
    }

    private static void WriteEndPointFields(IPEndPoint ep, out byte ipVersion, out ushort port, Span<byte> ipBytes16)
    {
        if (ep.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(ep), ep.Port, "Endpoint port must be in 1..65535.");
        }

        var addr = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
        if (IsDisallowedIp(addr))
        {
            throw new ArgumentException($"Endpoint IP address '{addr}' cannot be a wildcard or none address.", nameof(ep));
        }

        ipBytes16.Clear();
        port = (ushort)ep.Port;
        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            ipVersion = 4;
            _ = addr.TryWriteBytes(ipBytes16[..4], out _);
        }
        else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            ipVersion = 6;
            _ = addr.TryWriteBytes(ipBytes16, out _);
        }
        else
        {
            throw new ArgumentException($"Unsupported endpoint address family {addr.AddressFamily}.", nameof(ep));
        }
    }

    private static bool TryReadEndPointFields(byte ipVersion, ushort port, ReadOnlySpan<byte> ipBytes16, out IPEndPoint endPoint)
    {
        endPoint = null!;
        if (port == 0)
        {
            return false;
        }

        IPAddress addr;
        if (ipVersion == 4)
        {
            for (var i = 4; i < 16; i++)
            {
                if (ipBytes16[i] != 0)
                {
                    return false;
                }
            }

            addr = new IPAddress(ipBytes16[..4]);
        }
        else if (ipVersion == 6)
        {
            addr = new IPAddress(ipBytes16);
        }
        else
        {
            return false;
        }

        if (IsDisallowedIp(addr))
        {
            return false;
        }

        endPoint = new IPEndPoint(addr, port);
        return true;
    }

    private static bool IsDisallowedIp(IPAddress addr)
    {
        if (addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any) || addr.Equals(IPAddress.None))
        {
            return true;
        }

        if (addr.IsIPv4MappedToIPv6)
        {
            var mapped = addr.MapToIPv4();
            return mapped.Equals(IPAddress.Any) || mapped.Equals(IPAddress.None);
        }

        return false;
    }
}
