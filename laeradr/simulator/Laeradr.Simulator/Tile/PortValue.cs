using System.Runtime.CompilerServices;
using Laeradr.Isa.Model;

namespace Laeradr.Simulator.Tile;

/// <summary>
/// 32-bit hardware port reference: encodes a local (slot, port_slot), a root port, or the unwired sentinel.
/// </summary>
public readonly record struct PortValue(uint Raw)
{
    public const uint UnwiredRaw = 0xFFFF_FFFFu;
    private const uint RootBit = 0x8000_0000u;
    private const uint RootIndexMask = 0x7FFF_FFFFu;
    private const uint PortMask = 0x3u;

    public static PortValue Unwired => new(UnwiredRaw);

    public bool IsUnwired
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Raw == UnwiredRaw;
    }

    public bool IsRoot
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Raw != UnwiredRaw && (Raw & RootBit) != 0;
    }

    public bool IsLocalNode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Raw != UnwiredRaw && (Raw & RootBit) == 0;
    }

    public int SlotIndex
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)(Raw >> 2);
    }

    public PortSlot PortSlot
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (PortSlot)(Raw & PortMask);
    }

    public uint RootIndex
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Raw & RootIndexMask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PortValue FromSlot(int slotIndex, PortSlot portSlot) =>
        new(((uint)slotIndex << 2) | (uint)portSlot);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PortValue FromRoot(uint rootIndex) =>
        new(RootBit | (rootIndex & RootIndexMask));
}
