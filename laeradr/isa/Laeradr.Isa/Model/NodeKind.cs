namespace Laeradr.Isa.Model;

public enum NodeKind
{
    Era = 0,
    Comb = 1,
    Ref = 2,
    Swi = 3,
    Tag = 4,
    Num64 = 5,
    Err = 6,
    OpInt = 7,
    OpBit = 8,
    OpCmp = 9,
    OpFlt = 10,
    Chunk = 11,
    Proxy = 12,
    ExtMem = 13,
    Send = 14,
    Merge = 15,
    Cap = 16,
    ImmI8 = 17,
    ImmI16 = 18,
    ImmI32 = 19,
    ImmU8 = 20,
    ImmU16 = 21,
    ImmU32 = 22,
    ImmF32 = 23,
    ImmBool = 24,
    ImmSingleton = 25,
}

public enum PortSlot
{
    Principal = 0,
    Aux0 = 1,
    Aux1 = 2,
}

public enum PlacementHint
{
    None = 0,
    Together = 1,
    Spread = 2,
    Pin = 3,
    Frozen = 4,
}

public enum Num64SubKind
{
    I64 = 0,
    U64 = 1,
    F64 = 2,
}

public static class ErrCodes
{
    public const ushort Overflow = 1;
    public const ushort DivByZero = 2;
    public const ushort ContractViolation = 3;
    public const ushort Revoked = 4;
    public const ushort UserBase = 0x8000;

    public static bool IsValid(ushort code) =>
        code is Overflow or DivByZero or ContractViolation or Revoked || code >= UserBase;
}

public enum IntOp
{
    AddChecked = 0,
    SubChecked = 1,
    MulChecked = 2,
    DivChecked = 3,
    RemChecked = 4,
    AddWrap = 5,
    SubWrap = 6,
    MulWrap = 7,
    AddSat = 8,
    SubSat = 9,
    MulSat = 10,
    UAddChecked = 11,
    USubChecked = 12,
    UMulChecked = 13,
    UDivChecked = 14,
    URemChecked = 15,
    UAddSat = 16,
    USubSat = 17,
    UMulSat = 18,
    SignExtend = 19,
    ZeroExtend = 20,
    Truncate = 21,
}

public enum BitOp
{
    And = 0,
    Or = 1,
    Xor = 2,
    Shl = 3,
    Shr = 4,
    Sar = 5,
    Clz = 6,
    Popcnt = 7,
    Not = 8,
    Rotl = 9,
    Rotr = 10,
    Ctz = 11,
    Bswap = 12,
}

public enum CmpOp
{
    Eq = 0,
    Ne = 1,
    LtSigned = 2,
    LeSigned = 3,
    GtSigned = 4,
    GeSigned = 5,
    LtUnsigned = 6,
    LeUnsigned = 7,
    GtUnsigned = 8,
    GeUnsigned = 9,
    EqFloat = 10,
    NeFloat = 11,
    LtFloat = 12,
    LeFloat = 13,
    GtFloat = 14,
    GeFloat = 15,
}

public enum FltOp
{
    Add = 0,
    Sub = 1,
    Mul = 2,
    Div = 3,
    Sqrt = 4,
    Fma = 5,
    FromInt = 6,
    ToInt = 7,
    FromUInt = 8,
    ToUInt = 9,
    F32ToF64 = 10,
    F64ToF32 = 11,
    Abs = 12,
    Floor = 13,
    Ceil = 14,
    Min = 15,
    Max = 16,
}

public enum ChunkOp
{
    Const = 0,
    LoadElem = 1,
    StoreElem = 2,
    Slice = 3,
    Concat = 4,
}

public enum ExtMemOp
{
    Load = 0,
    Store = 1,
    LoadChunk = 2,
    StoreChunk = 3,
    LoadU8 = 4,
    StoreU8 = 5,
    LoadU32 = 6,
    StoreU32 = 7,
    CopyRange = 8,
    FillZero = 9,
}
