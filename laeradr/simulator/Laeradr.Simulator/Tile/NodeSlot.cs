using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Laeradr.Isa.Model;

namespace Laeradr.Simulator.Tile;

[Flags]
public enum CapPermissions
{
    None = 0,
    Send = 1 << 0,
    Receive = 1 << 1,
    Attenuate = 1 << 2,
    Read = 1 << 3,
    Write = 1 << 4,
    Admin = 1 << 5,
    All = Send | Receive | Attenuate | Read | Write | Admin,
}

/// <summary>
/// 16-byte fixed hardware node slot inside a tile's local node SRAM.
/// Carries a hardware-enforced capability tag bit in <see cref="Flags"/> that ordinary data/math
/// operations can never set.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct NodeSlot : IEquatable<NodeSlot>
{
    public const int ByteSize = 16;

    /// <summary>Hardware capability tag bit (bit 0). Only boot init or CAP_ATTENUATE may set this bit.</summary>
    public const byte CapTagBit = 0x01;

    /// <summary>Marks a binary op / external node in its curried stage (operand A captured in Aux0).</summary>
    public const byte CurriedBit = 0x02;

    /// <summary>Marks a free/unallocated slot.</summary>
    public const byte FreeKind = 0xFF;

    /// <summary>6-bit region ID stored in bits 2..7 of Flags (supports 0..63 regions per tile).</summary>
    private const int RegionShift = 2;
    private const byte RegionMask = 0xFC;

    [FieldOffset(0)]
    internal byte KindRaw;

    [FieldOffset(1)]
    internal byte FlagsRaw;

    [FieldOffset(2)]
    internal ushort SubOpOrLabelRaw;

    [FieldOffset(4)]
    internal PortValue PrincipalRaw;

    [FieldOffset(8)]
    internal PortValue Aux0Raw;

    [FieldOffset(12)]
    internal PortValue Aux1Raw;

    [FieldOffset(8)]
    internal ulong Payload64Raw;

    [FieldOffset(8)]
    internal uint PayloadLoRaw;

    [FieldOffset(12)]
    internal uint PayloadHiRaw;

    public readonly NodeKind Kind
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (NodeKind)KindRaw;
    }

    public readonly bool IsFree
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => KindRaw == FreeKind;
    }

    public readonly bool IsCapabilityTagged
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (FlagsRaw & CapTagBit) != 0;
    }

    public readonly bool IsCurried
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (FlagsRaw & CurriedBit) != 0;
    }

    public readonly byte RegionId
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (byte)(FlagsRaw >> RegionShift);
    }

    public readonly ushort SubOpOrLabel
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => SubOpOrLabelRaw;
    }

    public readonly PortValue Principal
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => PrincipalRaw;
    }

    public readonly PortValue Aux0
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Aux0Raw;
    }

    public readonly PortValue Aux1
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Aux1Raw;
    }

    public readonly ulong Payload64
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Payload64Raw;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte MakeFlags(byte regionId, bool isCurried = false, bool capTag = false)
    {
        var flags = (byte)((regionId << RegionShift) & RegionMask);
        if (isCurried)
        {
            flags |= CurriedBit;
        }

        if (capTag)
        {
            flags |= CapTagBit;
        }

        return flags;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetRegionId(byte regionId)
    {
        FlagsRaw = (byte)((FlagsRaw & ~RegionMask) | ((regionId << RegionShift) & RegionMask));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal PortValue GetPort(PortSlot portSlot) => portSlot switch
    {
        PortSlot.Principal => PrincipalRaw,
        PortSlot.Aux0 => Aux0Raw,
        PortSlot.Aux1 => Aux1Raw,
        _ => PortValue.Unwired,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetPort(PortSlot portSlot, PortValue value)
    {
        switch (portSlot)
        {
            case PortSlot.Principal:
                PrincipalRaw = value;
                break;
            case PortSlot.Aux0:
                Aux0Raw = value;
                break;
            case PortSlot.Aux1:
                Aux1Raw = value;
                break;
        }
    }

    public readonly bool Equals(NodeSlot other) =>
        KindRaw == other.KindRaw
        && FlagsRaw == other.FlagsRaw
        && SubOpOrLabelRaw == other.SubOpOrLabelRaw
        && PrincipalRaw == other.PrincipalRaw
        && Payload64Raw == other.Payload64Raw;

    public override readonly bool Equals(object? obj) => obj is NodeSlot other && Equals(other);

    public override readonly int GetHashCode() =>
        HashCode.Combine(KindRaw, FlagsRaw, SubOpOrLabelRaw, PrincipalRaw, Payload64Raw);

    public static bool operator ==(NodeSlot left, NodeSlot right) => left.Equals(right);

    public static bool operator !=(NodeSlot left, NodeSlot right) => !left.Equals(right);
}
