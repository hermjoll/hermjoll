namespace Laeradr.Peripherals.Nic;

/// <summary>
/// Abstract link backend underlying <see cref="NicEdgeActor"/> (SPEC-HARDWARE-NIC Section 5).
/// Keeps local virtual switches, host UDP/IP tunnels, and future FPGA PHYs completely opaque
/// below the raw-frame hardware boundary.
/// </summary>
public interface INicLinkBackend
{
    bool IsLinkUp { get; }

    uint LinkSpeedMbps { get; }

    void AttachEndpoint(
        ulong hwAddr,
        ushort edgeTileId,
        Action<NicFrameHeader, ReadOnlyMemory<byte>> onReceiveFrame);

    void DetachEndpoint(ulong hwAddr);

    TxStatus Transmit(NicFrameHeader header, ReadOnlySpan<byte> payload, ulong txSequence);
}
