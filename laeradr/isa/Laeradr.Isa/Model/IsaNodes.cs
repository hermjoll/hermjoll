namespace Laeradr.Isa.Model;

public readonly record struct PortRef(bool IsRoot, uint Index, PortSlot Slot)
{
    public static PortRef Root(uint rootIndex) => new(true, rootIndex, PortSlot.Principal);

    public static PortRef Node(uint nodeIndex, PortSlot slot) => new(false, nodeIndex, slot);
}

public readonly record struct Wire(PortRef A, PortRef B);

public readonly record struct ActivePair(uint NodeA, uint NodeB);

public readonly record struct SeamMetadata(
    ushort BoundaryWidth,
    uint EstimatedWork,
    uint EstimatedSlots,
    PlacementHint PlacementHint)
{
    public static SeamMetadata Default => new(0, 0, 0, PlacementHint.None);
}

/// <summary>
/// Helpers for 32-bit local REF indices: bit 31 = 0 indexes local templates; bit 31 = 1 indexes external imports.
/// </summary>
public static class RefTarget
{
    public const uint ExternalBit = 0x8000_0000u;
    public const uint IndexMask = 0x7FFF_FFFFu;

    public static uint LocalTemplate(uint templateIndex)
    {
        if ((templateIndex & ExternalBit) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(templateIndex), templateIndex, "Local template index must be < 2^31.");
        }

        return templateIndex;
    }

    public static uint ExternalImport(uint importIndex)
    {
        if ((importIndex & ExternalBit) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(importIndex), importIndex, "Import index must be < 2^31.");
        }

        return importIndex | ExternalBit;
    }

    public static bool IsExternal(uint rawTarget) => (rawTarget & ExternalBit) != 0;

    public static uint GetIndex(uint rawTarget) => rawTarget & IndexMask;
}

/// <summary>
/// Fixed-width (16-byte on disk) node descriptor inside a Laeradr net template.
/// </summary>
public readonly record struct NodeDescriptor(
    NodeKind Kind,
    byte AuxCount,
    ushort SubOpOrLabel,
    ulong Payload)
{
    public static NodeDescriptor Era() => new(NodeKind.Era, 0, 0, 0);

    public static NodeDescriptor Con() => new(NodeKind.Comb, 2, 0, 0);

    public static NodeDescriptor Dup(ushort label)
    {
        if (label == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(label), label, "DUP label must be in 1..65535 (0 is reserved for CON).");
        }

        return new NodeDescriptor(NodeKind.Comb, 2, label, 0);
    }

    public static NodeDescriptor Ref(uint refTarget, byte auxCount = 1) =>
        new(NodeKind.Ref, auxCount, 0, refTarget);

    public static NodeDescriptor Swi() => new(NodeKind.Swi, 2, 0, 0);

    public static NodeDescriptor Tag(uint tagId) => new(NodeKind.Tag, 1, 0, tagId);

    public static NodeDescriptor Num64I64(long value) =>
        new(NodeKind.Num64, 0, (ushort)Num64SubKind.I64, unchecked((ulong)value));

    public static NodeDescriptor Num64U64(ulong value) =>
        new(NodeKind.Num64, 0, (ushort)Num64SubKind.U64, value);

    public static NodeDescriptor Num64F64(double value) =>
        new(NodeKind.Num64, 0, (ushort)Num64SubKind.F64, BitConverter.DoubleToUInt64Bits(value));

    public static NodeDescriptor Err(ushort code) => new(NodeKind.Err, 0, code, 0);

    public static NodeDescriptor OpInt(IntOp op) => new(NodeKind.OpInt, 2, (ushort)op, 0);

    public static NodeDescriptor OpBit(BitOp op) => new(NodeKind.OpBit, 2, (ushort)op, 0);

    public static NodeDescriptor OpCmp(CmpOp op) => new(NodeKind.OpCmp, 2, (ushort)op, 0);

    public static NodeDescriptor OpFlt(FltOp op) => new(NodeKind.OpFlt, 2, (ushort)op, 0);

    public static NodeDescriptor ChunkConst(uint chunkIndex) =>
        new(NodeKind.Chunk, 0, (ushort)ChunkOp.Const, chunkIndex);

    public static NodeDescriptor ChunkOperation(ChunkOp op) =>
        new(NodeKind.Chunk, op == ChunkOp.Const ? (byte)0 : (byte)2, (ushort)op, 0);

    public static NodeDescriptor Proxy(ushort tileId, uint remoteSlot, ushort remotePort) =>
        new(NodeKind.Proxy, 1, 0, PackProxy(tileId, remoteSlot, remotePort));

    public static NodeDescriptor ExtMem(ExtMemOp op) => new(NodeKind.ExtMem, 2, (ushort)op, 0);

    public static NodeDescriptor Send() => new(NodeKind.Send, 2, 0, 0);

    public static NodeDescriptor Merge() => new(NodeKind.Merge, 2, 0, 0);

    public static NodeDescriptor Cap(uint targetId, uint generation, ushort permissions) =>
        new(NodeKind.Cap, 0, permissions, PackCap(targetId, generation));

    public static NodeDescriptor ImmI8(sbyte value) =>
        new(NodeKind.ImmI8, 0, 0, unchecked((byte)value));

    public static NodeDescriptor ImmI16(short value) =>
        new(NodeKind.ImmI16, 0, 0, unchecked((ushort)value));

    public static NodeDescriptor ImmI32(int value) =>
        new(NodeKind.ImmI32, 0, 0, unchecked((uint)value));

    public static NodeDescriptor ImmU8(byte value) => new(NodeKind.ImmU8, 0, 0, value);

    public static NodeDescriptor ImmU16(ushort value) => new(NodeKind.ImmU16, 0, 0, value);

    public static NodeDescriptor ImmU32(uint value) => new(NodeKind.ImmU32, 0, 0, value);

    public static NodeDescriptor ImmF32(float value) =>
        new(NodeKind.ImmF32, 0, 0, BitConverter.SingleToUInt32Bits(value));

    public static NodeDescriptor ImmBool(bool value) =>
        new(NodeKind.ImmBool, 0, 0, value ? 1UL : 0UL);

    public static NodeDescriptor ImmSingleton(uint tagId) =>
        new(NodeKind.ImmSingleton, 0, 0, tagId);

    public static ulong PackProxy(ushort tileId, uint remoteSlot, ushort remotePort) =>
        ((ulong)tileId << 48) | ((ulong)remoteSlot << 16) | remotePort;

    public static (ushort TileId, uint RemoteSlot, ushort RemotePort) UnpackProxy(ulong payload) =>
        ((ushort)(payload >> 48), (uint)(payload >> 16), (ushort)payload);

    public static ulong PackCap(uint targetId, uint generation) =>
        ((ulong)targetId << 32) | generation;

    public static (uint TargetId, uint Generation) UnpackCap(ulong payload) =>
        ((uint)(payload >> 32), (uint)payload);
}
