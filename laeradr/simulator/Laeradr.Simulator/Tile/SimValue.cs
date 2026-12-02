using System.Collections.Immutable;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Memory;

namespace Laeradr.Simulator.Tile;

public enum SimValueKind
{
    Unwired = 0,
    Era = 1,
    I8 = 2,
    I16 = 3,
    I32 = 4,
    I64 = 5,
    U8 = 6,
    U16 = 7,
    U32 = 8,
    U64 = 9,
    F32 = 10,
    F64 = 11,
    Bool = 12,
    Singleton = 13,
    Err = 14,
    Comb = 15,
    Tag = 16,
    Chunk = 17,
    Cap = 18,
    Proxy = 19,
    Ref = 20,
    Other = 21,
}

/// <summary>
/// Materialized normal-form value read out from a root port after simulation.
/// </summary>
public sealed record SimValue(
    SimValueKind Kind,
    ulong RawScalar = 0,
    ushort LabelOrCode = 0,
    bool IsCapabilityTagged = false,
    SimValue? Left = null,
    SimValue? Right = null,
    ImmutableArray<byte> ChunkBytes = default,
    ProxyAddress? ProxyTarget = null)
{
    public sbyte AsI8() => unchecked((sbyte)RawScalar);

    public short AsI16() => unchecked((short)RawScalar);

    public int AsI32() => unchecked((int)RawScalar);

    public long AsI64() => unchecked((long)RawScalar);

    public byte AsU8() => unchecked((byte)RawScalar);

    public ushort AsU16() => unchecked((ushort)RawScalar);

    public uint AsU32() => unchecked((uint)RawScalar);

    public ulong AsU64() => RawScalar;

    public float AsF32() => BitConverter.UInt32BitsToSingle(unchecked((uint)RawScalar));

    public double AsF64() => BitConverter.UInt64BitsToDouble(RawScalar);

    public bool AsBool() => RawScalar != 0;

    public uint AsSingletonTag() => unchecked((uint)RawScalar);

    public ushort AsErrorCode() => LabelOrCode;

    public (uint TargetId, uint Generation, CapPermissions Permissions) AsCap()
    {
        var (targetId, generation) = NodeDescriptor.UnpackCap(RawScalar);
        return (targetId, generation, (CapPermissions)LabelOrCode);
    }

    public bool StructurallyEquals(SimValue? other)
    {
        if (other is null || Kind != other.Kind || RawScalar != other.RawScalar || LabelOrCode != other.LabelOrCode || IsCapabilityTagged != other.IsCapabilityTagged)
        {
            return false;
        }

        if (ProxyTarget != other.ProxyTarget)
        {
            return false;
        }

        if (ChunkBytes.IsDefault != other.ChunkBytes.IsDefault)
        {
            return false;
        }

        if (!ChunkBytes.IsDefault && !ChunkBytes.AsSpan().SequenceEqual(other.ChunkBytes.AsSpan()))
        {
            return false;
        }

        if ((Left is null) != (other.Left is null) || (Right is null) != (other.Right is null))
        {
            return false;
        }

        if (Left is not null && !Left.StructurallyEquals(other.Left))
        {
            return false;
        }

        if (Right is not null && !Right.StructurallyEquals(other.Right))
        {
            return false;
        }

        return true;
    }
}
