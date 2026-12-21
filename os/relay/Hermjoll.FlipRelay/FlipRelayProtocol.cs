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

    public static bool IsValidUnicastHwAddr(ulong hwAddr) => UdpRelayProtocol.IsValidUnicastHwAddr(hwAddr);

    public static bool TryPeekKind(ReadOnlySpan<byte> datagram, out UdpRelayMessageKind kind, out byte hopLimit) =>
        UdpRelayProtocol.TryPeekKind(datagram, out kind, out hopLimit);

    public static bool TryDecodeKeepalive(ReadOnlySpan<byte> datagram, out UdpRelayKeepalive keepalive) =>
        UdpRelayProtocol.TryDecodeKeepalive(datagram, out keepalive);

    public static bool TryDecodeEndpointObserve(ReadOnlySpan<byte> datagram, out UdpRelayEndpointObserve observe) =>
        UdpRelayProtocol.TryDecodeEndpointObserve(datagram, out observe);

    public static byte[] EncodeEndpointReport(ulong echoNonce, IPEndPoint observedEndPoint, uint activePeersHint) =>
        UdpRelayProtocol.EncodeEndpointReport(echoNonce, observedEndPoint, activePeersHint);

    public static bool TryDecodePunchRequest(ReadOnlySpan<byte> datagram, out UdpRelayPunchRequest request) =>
        UdpRelayProtocol.TryDecodePunchRequest(datagram, out request);

    public static byte[] EncodePunchInstruction(ulong peerHwAddr, ulong recipientHwAddr, ulong punchNonce, IPEndPoint peerEndPoint) =>
        UdpRelayProtocol.EncodePunchInstruction(peerHwAddr, recipientHwAddr, punchNonce, peerEndPoint);

    public static bool TryDecodeRelayForward(ReadOnlyMemory<byte> datagram, out UdpRelayForwardEnvelope envelope) =>
        UdpRelayProtocol.TryDecodeRelayForward(datagram, out envelope);

    public static byte[] EncodeRelayForward(byte hopLimit, ulong srcHwAddr, ulong dstHwAddr, ReadOnlySpan<byte> opaquePayload) =>
        UdpRelayProtocol.EncodeRelayForward(hopLimit, srcHwAddr, dstHwAddr, opaquePayload);
}
