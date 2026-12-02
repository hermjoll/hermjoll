using Laeradr.Isa.Model;

namespace Laeradr.Simulator.Memory;

/// <summary>
/// Cross-tile proxy address targeting (TileId, RemoteSlot, RemotePort).
/// </summary>
public readonly record struct ProxyAddress(ushort TileId, uint RemoteSlot, PortSlot RemotePort)
{
    public ulong Pack() => NodeDescriptor.PackProxy(TileId, RemoteSlot, (ushort)RemotePort);

    public static ProxyAddress Unpack(ulong payload)
    {
        var (tileId, remoteSlot, remotePort) = NodeDescriptor.UnpackProxy(payload);
        return new ProxyAddress(tileId, remoteSlot, (PortSlot)remotePort);
    }

    public uint PackSlotAndPort() => (RemoteSlot << 2) | ((uint)RemotePort & 0x3u);

    public static ProxyAddress FromTileAndSlotPort(ushort tileId, uint slotAndPort) =>
        new(tileId, slotAndPort >> 2, (PortSlot)(slotAndPort & 0x3u));
}
