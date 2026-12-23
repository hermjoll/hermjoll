using System.Net;
using Laeradr.Peripherals.Nic;

namespace Hermjoll.FlipRelay;

/// <summary>
/// Wire-framing facade for <see cref="FlipRelayServer"/>, backed by the single-source-of-truth
/// <see cref="UdpRelayProtocol"/> definitions in <c>Laeradr.Peripherals.Nic</c>.
/// </summary>
public static class FlipRelayProtocol
{
    public const int MaxOpaquePayloadBytes = UdpRelayProtocol.MaxOpaquePayloadBytes;
    public const int MaxDatagramBytes = UdpRelayProtocol.MaxDatagramBytes;
    public const byte DefaultHopLimit = UdpRelayProtocol.DefaultHopLimit;
    public const uint DefaultNetworkId = UdpRelayProtocol.DefaultNetworkId;
    public const uint DefaultNetworkEpoch = UdpRelayProtocol.DefaultNetworkEpoch;
    public const int EpochMismatchAdvisorySize = UdpRelayProtocol.EpochMismatchAdvisorySize;

    public static bool IsValidUnicastHwAddr(ulong hwAddr) => UdpRelayProtocol.IsValidUnicastHwAddr(hwAddr);

    public static bool TryPeekKind(ReadOnlySpan<byte> datagram, out UdpRelayMessageKind kind, out byte hopLimit) =>
        UdpRelayProtocol.TryPeekKind(datagram, out kind, out hopLimit);

    public static bool TryDecodeKeepalive(ReadOnlySpan<byte> datagram, out UdpRelayKeepalive keepalive) =>
        UdpRelayProtocol.TryDecodeKeepalive(datagram, out keepalive);

    public static bool TryDecodeEndpointObserve(ReadOnlySpan<byte> datagram, out UdpRelayEndpointObserve observe) =>
        UdpRelayProtocol.TryDecodeEndpointObserve(datagram, out observe);

    public static byte[] EncodeEndpointReport(
        ulong echoNonce,
        IPEndPoint observedEndPoint,
        uint activePeersHint,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch) =>
        UdpRelayProtocol.EncodeEndpointReport(echoNonce, observedEndPoint, activePeersHint, networkId, networkEpoch);

    public static bool TryDecodePunchRequest(ReadOnlySpan<byte> datagram, out UdpRelayPunchRequest request) =>
        UdpRelayProtocol.TryDecodePunchRequest(datagram, out request);

    public static byte[] EncodePunchInstruction(
        ulong peerHwAddr,
        ulong recipientHwAddr,
        ulong punchNonce,
        IPEndPoint peerEndPoint,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch) =>
        UdpRelayProtocol.EncodePunchInstruction(peerHwAddr, recipientHwAddr, punchNonce, peerEndPoint, networkId, networkEpoch);

    public static bool TryDecodeRelayForward(ReadOnlyMemory<byte> datagram, out UdpRelayForwardEnvelope envelope) =>
        UdpRelayProtocol.TryDecodeRelayForward(datagram, out envelope);

    public static byte[] EncodeRelayForward(
        byte hopLimit,
        ulong srcHwAddr,
        ulong dstHwAddr,
        ReadOnlySpan<byte> opaquePayload,
        uint networkId = DefaultNetworkId,
        uint networkEpoch = DefaultNetworkEpoch) =>
        UdpRelayProtocol.EncodeRelayForward(hopLimit, srcHwAddr, dstHwAddr, opaquePayload, networkId, networkEpoch);

    public static byte[] EncodeEpochMismatchAdvisory(
        uint relayNetworkId,
        uint relayNetworkEpoch,
        ushort reasonCode,
        ushort flags = 0) =>
        UdpRelayProtocol.EncodeEpochMismatchAdvisory(relayNetworkId, relayNetworkEpoch, reasonCode, flags);

    public static bool TryDecodeEpochMismatchAdvisory(ReadOnlySpan<byte> datagram, out UdpRelayEpochMismatchAdvisory advisory) =>
        UdpRelayProtocol.TryDecodeEpochMismatchAdvisory(datagram, out advisory);
}
