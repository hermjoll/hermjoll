using System.Collections.Frozen;
using Laeradr.Isa.Model;

namespace Laeradr.Isa.Asm;

internal static class LasmFormatTable
{
    public static readonly FrozenDictionary<IntOp, string> IntOpToName = new Dictionary<IntOp, string>
    {
        [IntOp.AddChecked] = "ADD_CHECKED",
        [IntOp.SubChecked] = "SUB_CHECKED",
        [IntOp.MulChecked] = "MUL_CHECKED",
        [IntOp.DivChecked] = "DIV_CHECKED",
        [IntOp.RemChecked] = "REM_CHECKED",
        [IntOp.AddWrap] = "ADD_WRAP",
        [IntOp.SubWrap] = "SUB_WRAP",
        [IntOp.MulWrap] = "MUL_WRAP",
        [IntOp.AddSat] = "ADD_SAT",
        [IntOp.SubSat] = "SUB_SAT",
        [IntOp.MulSat] = "MUL_SAT",
        [IntOp.UAddChecked] = "UADD_CHECKED",
        [IntOp.USubChecked] = "USUB_CHECKED",
        [IntOp.UMulChecked] = "UMUL_CHECKED",
        [IntOp.UDivChecked] = "UDIV_CHECKED",
        [IntOp.URemChecked] = "UREM_CHECKED",
        [IntOp.UAddSat] = "UADD_SAT",
        [IntOp.USubSat] = "USUB_SAT",
        [IntOp.UMulSat] = "UMUL_SAT",
        [IntOp.SignExtend] = "SIGN_EXTEND",
        [IntOp.ZeroExtend] = "ZERO_EXTEND",
        [IntOp.Truncate] = "TRUNCATE",
    }.ToFrozenDictionary();

    public static readonly FrozenDictionary<string, IntOp> NameToIntOp =
        IntOpToName.ToFrozenDictionary(static kv => kv.Value, static kv => kv.Key, StringComparer.Ordinal);

    public static readonly FrozenDictionary<BitOp, string> BitOpToName = new Dictionary<BitOp, string>
    {
        [BitOp.And] = "AND",
        [BitOp.Or] = "OR",
        [BitOp.Xor] = "XOR",
        [BitOp.Shl] = "SHL",
        [BitOp.Shr] = "SHR",
        [BitOp.Sar] = "SAR",
        [BitOp.Clz] = "CLZ",
        [BitOp.Popcnt] = "POPCNT",
        [BitOp.Not] = "NOT",
        [BitOp.Rotl] = "ROTL",
        [BitOp.Rotr] = "ROTR",
        [BitOp.Ctz] = "CTZ",
        [BitOp.Bswap] = "BSWAP",
    }.ToFrozenDictionary();

    public static readonly FrozenDictionary<string, BitOp> NameToBitOp =
        BitOpToName.ToFrozenDictionary(static kv => kv.Value, static kv => kv.Key, StringComparer.Ordinal);

    public static readonly FrozenDictionary<CmpOp, string> CmpOpToName = new Dictionary<CmpOp, string>
    {
        [CmpOp.Eq] = "EQ",
        [CmpOp.Ne] = "NE",
        [CmpOp.LtSigned] = "LT_S",
        [CmpOp.LeSigned] = "LE_S",
        [CmpOp.GtSigned] = "GT_S",
        [CmpOp.GeSigned] = "GE_S",
        [CmpOp.LtUnsigned] = "LT_U",
        [CmpOp.LeUnsigned] = "LE_U",
        [CmpOp.GtUnsigned] = "GT_U",
        [CmpOp.GeUnsigned] = "GE_U",
        [CmpOp.EqFloat] = "EQ_F",
        [CmpOp.NeFloat] = "NE_F",
        [CmpOp.LtFloat] = "LT_F",
        [CmpOp.LeFloat] = "LE_F",
        [CmpOp.GtFloat] = "GT_F",
        [CmpOp.GeFloat] = "GE_F",
    }.ToFrozenDictionary();

    public static readonly FrozenDictionary<string, CmpOp> NameToCmpOp =
        CmpOpToName.ToFrozenDictionary(static kv => kv.Value, static kv => kv.Key, StringComparer.Ordinal);

    public static readonly FrozenDictionary<FltOp, string> FltOpToName = new Dictionary<FltOp, string>
    {
        [FltOp.Add] = "ADD",
        [FltOp.Sub] = "SUB",
        [FltOp.Mul] = "MUL",
        [FltOp.Div] = "DIV",
        [FltOp.Sqrt] = "SQRT",
        [FltOp.Fma] = "FMA",
        [FltOp.FromInt] = "FROM_INT",
        [FltOp.ToInt] = "TO_INT",
        [FltOp.FromUInt] = "FROM_UINT",
        [FltOp.ToUInt] = "TO_UINT",
        [FltOp.F32ToF64] = "F32_TO_F64",
        [FltOp.F64ToF32] = "F64_TO_F32",
        [FltOp.Abs] = "ABS",
        [FltOp.Floor] = "FLOOR",
        [FltOp.Ceil] = "CEIL",
        [FltOp.Min] = "MIN",
        [FltOp.Max] = "MAX",
    }.ToFrozenDictionary();

    public static readonly FrozenDictionary<string, FltOp> NameToFltOp =
        FltOpToName.ToFrozenDictionary(static kv => kv.Value, static kv => kv.Key, StringComparer.Ordinal);

    public static readonly FrozenDictionary<ChunkOp, string> ChunkOpToName = new Dictionary<ChunkOp, string>
    {
        [ChunkOp.Const] = "CONST",
        [ChunkOp.LoadElem] = "LOAD_ELEM",
        [ChunkOp.StoreElem] = "STORE_ELEM",
        [ChunkOp.Slice] = "SLICE",
        [ChunkOp.Concat] = "CONCAT",
    }.ToFrozenDictionary();

    public static readonly FrozenDictionary<string, ChunkOp> NameToChunkOp =
        ChunkOpToName.ToFrozenDictionary(static kv => kv.Value, static kv => kv.Key, StringComparer.Ordinal);

    public static readonly FrozenDictionary<ExtMemOp, string> ExtMemOpToName = new Dictionary<ExtMemOp, string>
    {
        [ExtMemOp.Load] = "LOAD",
        [ExtMemOp.Store] = "STORE",
        [ExtMemOp.LoadChunk] = "LOAD_CHUNK",
        [ExtMemOp.StoreChunk] = "STORE_CHUNK",
        [ExtMemOp.LoadU8] = "LOAD_U8",
        [ExtMemOp.StoreU8] = "STORE_U8",
        [ExtMemOp.LoadU32] = "LOAD_U32",
        [ExtMemOp.StoreU32] = "STORE_U32",
        [ExtMemOp.CopyRange] = "COPY_RANGE",
        [ExtMemOp.FillZero] = "FILL_ZERO",
    }.ToFrozenDictionary();

    public static readonly FrozenDictionary<string, ExtMemOp> NameToExtMemOp =
        ExtMemOpToName.ToFrozenDictionary(static kv => kv.Value, static kv => kv.Key, StringComparer.Ordinal);

    public static readonly FrozenDictionary<PlacementHint, string> HintToName = new Dictionary<PlacementHint, string>
    {
        [PlacementHint.Together] = "@together",
        [PlacementHint.Spread] = "@spread",
        [PlacementHint.Pin] = "@pin",
        [PlacementHint.Frozen] = "@frozen",
    }.ToFrozenDictionary();

    public static readonly FrozenDictionary<string, PlacementHint> NameToHint =
        HintToName.ToFrozenDictionary(static kv => kv.Value, static kv => kv.Key, StringComparer.Ordinal);
}
