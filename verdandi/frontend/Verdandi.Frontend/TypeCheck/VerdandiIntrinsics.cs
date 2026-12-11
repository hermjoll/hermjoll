namespace Verdandi.Frontend.TypeCheck;

/// <summary>
/// Built-in zero-overhead compiler intrinsic methods on numeric primitives, <c>string</c>, and <c>Array</c>.
/// Shared across <see cref="TypeChecker"/>, the reference interpreter, and the Laeradr compiler.
/// </summary>
public enum VerdandiIntrinsicKind
{
    // Bitwise
    BitAnd,
    BitOr,
    BitXor,
    BitNot,
    Shl,
    Shr,
    Sar,
    Rotl,
    Rotr,
    Clz,
    Ctz,
    Popcnt,
    Bswap,

    // Wrapping & saturating arithmetic
    AddWrap,
    SubWrap,
    MulWrap,
    AddSat,
    SubSat,
    MulSat,

    // Numeric conversions
    ToI8,
    ToI16,
    ToI32,
    ToI64,
    ToU8,
    ToU16,
    ToU32,
    ToU64,
    ToF32,
    ToF64,

    // Float helpers
    Sqrt,
    Abs,
    Floor,
    Ceil,
    Min,
    Max,

    // String byte access & slicing
    StringByteLen,
    StringByteAt,
    StringSlice,
    StringConcat,

    // Array helpers
    ArrayLen,
    ArrayGet,
    ArraySet,
    ArraySlice,
}

public sealed record IntrinsicParam(string Name, VerdandiType ExpectedType, bool AllowAnyInteger = false);

public sealed record IntrinsicSignature(
    VerdandiIntrinsicKind Kind,
    string MethodName,
    IReadOnlyList<IntrinsicParam> Parameters,
    VerdandiType ReturnType,
    bool AllowsSingleArgPunning);

/// <summary>
/// Resolves built-in compiler-intrinsic methods on primitives, <c>string</c>, and <c>Array</c>.
/// </summary>
public static class VerdandiIntrinsics
{
    public static bool TryResolve(
        VerdandiType receiverType,
        string methodName,
        out IntrinsicSignature? signature)
    {
        ArgumentNullException.ThrowIfNull(receiverType);
        ArgumentNullException.ThrowIfNull(methodName);

        var baseType = Unwrap(receiverType);

        if (baseType is PrimitiveType prim)
        {
            if (prim.IsInteger)
            {
                return TryResolveIntegerIntrinsic(prim, methodName, out signature);
            }

            if (prim.IsFloat)
            {
                return TryResolveFloatIntrinsic(prim, methodName, out signature);
            }

            if (prim == PrimitiveType.Str)
            {
                return TryResolveStringIntrinsic(methodName, out signature);
            }
        }

        if (baseType is NominalType { Kind: NominalKind.Array } arr)
        {
            return TryResolveArrayIntrinsic(arr, methodName, out signature);
        }

        signature = null;
        return false;
    }

    private static bool TryResolveIntegerIntrinsic(
        PrimitiveType receiver,
        string methodName,
        out IntrinsicSignature? signature)
    {
        if (TryResolveNumericConversion(methodName, out signature))
        {
            return true;
        }

        signature = methodName switch
        {
            "BitAnd" => new IntrinsicSignature(VerdandiIntrinsicKind.BitAnd, methodName, [new("other", receiver)], receiver, true),
            "BitOr" => new IntrinsicSignature(VerdandiIntrinsicKind.BitOr, methodName, [new("other", receiver)], receiver, true),
            "BitXor" => new IntrinsicSignature(VerdandiIntrinsicKind.BitXor, methodName, [new("other", receiver)], receiver, true),
            "BitNot" => new IntrinsicSignature(VerdandiIntrinsicKind.BitNot, methodName, [], receiver, false),
            "Shl" => new IntrinsicSignature(VerdandiIntrinsicKind.Shl, methodName, [new("bits", PrimitiveType.U32, AllowAnyInteger: true)], receiver, true),
            "Shr" => new IntrinsicSignature(VerdandiIntrinsicKind.Shr, methodName, [new("bits", PrimitiveType.U32, AllowAnyInteger: true)], receiver, true),
            "Sar" => new IntrinsicSignature(VerdandiIntrinsicKind.Sar, methodName, [new("bits", PrimitiveType.U32, AllowAnyInteger: true)], receiver, true),
            "Rotl" => new IntrinsicSignature(VerdandiIntrinsicKind.Rotl, methodName, [new("bits", PrimitiveType.U32, AllowAnyInteger: true)], receiver, true),
            "Rotr" => new IntrinsicSignature(VerdandiIntrinsicKind.Rotr, methodName, [new("bits", PrimitiveType.U32, AllowAnyInteger: true)], receiver, true),
            "Clz" => new IntrinsicSignature(VerdandiIntrinsicKind.Clz, methodName, [], PrimitiveType.U32, false),
            "Ctz" => new IntrinsicSignature(VerdandiIntrinsicKind.Ctz, methodName, [], PrimitiveType.U32, false),
            "Popcnt" => new IntrinsicSignature(VerdandiIntrinsicKind.Popcnt, methodName, [], PrimitiveType.U32, false),
            "Bswap" => new IntrinsicSignature(VerdandiIntrinsicKind.Bswap, methodName, [], receiver, false),
            "AddWrap" => new IntrinsicSignature(VerdandiIntrinsicKind.AddWrap, methodName, [new("other", receiver)], receiver, true),
            "SubWrap" => new IntrinsicSignature(VerdandiIntrinsicKind.SubWrap, methodName, [new("other", receiver)], receiver, true),
            "MulWrap" => new IntrinsicSignature(VerdandiIntrinsicKind.MulWrap, methodName, [new("other", receiver)], receiver, true),
            "AddSat" => new IntrinsicSignature(VerdandiIntrinsicKind.AddSat, methodName, [new("other", receiver)], receiver, true),
            "SubSat" => new IntrinsicSignature(VerdandiIntrinsicKind.SubSat, methodName, [new("other", receiver)], receiver, true),
            "MulSat" => new IntrinsicSignature(VerdandiIntrinsicKind.MulSat, methodName, [new("other", receiver)], receiver, true),
            _ => null,
        };

        return signature is not null;
    }

    private static bool TryResolveFloatIntrinsic(
        PrimitiveType receiver,
        string methodName,
        out IntrinsicSignature? signature)
    {
        if (TryResolveNumericConversion(methodName, out signature))
        {
            return true;
        }

        signature = methodName switch
        {
            "Sqrt" => new IntrinsicSignature(VerdandiIntrinsicKind.Sqrt, methodName, [], receiver, false),
            "Abs" => new IntrinsicSignature(VerdandiIntrinsicKind.Abs, methodName, [], receiver, false),
            "Floor" => new IntrinsicSignature(VerdandiIntrinsicKind.Floor, methodName, [], receiver, false),
            "Ceil" => new IntrinsicSignature(VerdandiIntrinsicKind.Ceil, methodName, [], receiver, false),
            "Min" => new IntrinsicSignature(VerdandiIntrinsicKind.Min, methodName, [new("other", receiver)], receiver, true),
            "Max" => new IntrinsicSignature(VerdandiIntrinsicKind.Max, methodName, [new("other", receiver)], receiver, true),
            _ => null,
        };

        return signature is not null;
    }

    private static bool TryResolveNumericConversion(string methodName, out IntrinsicSignature? signature)
    {
        signature = methodName switch
        {
            "ToI8" => new IntrinsicSignature(VerdandiIntrinsicKind.ToI8, methodName, [], PrimitiveType.I8, false),
            "ToI16" => new IntrinsicSignature(VerdandiIntrinsicKind.ToI16, methodName, [], PrimitiveType.I16, false),
            "ToI32" => new IntrinsicSignature(VerdandiIntrinsicKind.ToI32, methodName, [], PrimitiveType.I32, false),
            "ToI64" => new IntrinsicSignature(VerdandiIntrinsicKind.ToI64, methodName, [], PrimitiveType.I64, false),
            "ToU8" => new IntrinsicSignature(VerdandiIntrinsicKind.ToU8, methodName, [], PrimitiveType.U8, false),
            "ToU16" => new IntrinsicSignature(VerdandiIntrinsicKind.ToU16, methodName, [], PrimitiveType.U16, false),
            "ToU32" => new IntrinsicSignature(VerdandiIntrinsicKind.ToU32, methodName, [], PrimitiveType.U32, false),
            "ToU64" => new IntrinsicSignature(VerdandiIntrinsicKind.ToU64, methodName, [], PrimitiveType.U64, false),
            "ToF32" => new IntrinsicSignature(VerdandiIntrinsicKind.ToF32, methodName, [], PrimitiveType.F32, false),
            "ToF64" => new IntrinsicSignature(VerdandiIntrinsicKind.ToF64, methodName, [], PrimitiveType.F64, false),
            _ => null,
        };

        return signature is not null;
    }

    private static bool TryResolveStringIntrinsic(string methodName, out IntrinsicSignature? signature)
    {
        signature = methodName switch
        {
            "ByteLen" or "len" or "length" => new IntrinsicSignature(VerdandiIntrinsicKind.StringByteLen, methodName, [], PrimitiveType.I32, false),
            "ByteAt" => new IntrinsicSignature(VerdandiIntrinsicKind.StringByteAt, methodName, [new("index", PrimitiveType.I32, AllowAnyInteger: true)], PrimitiveType.U8, true),
            "Slice" => new IntrinsicSignature(VerdandiIntrinsicKind.StringSlice, methodName, [new("start", PrimitiveType.I32, AllowAnyInteger: true), new("length", PrimitiveType.I32, AllowAnyInteger: true)], PrimitiveType.Str, false),
            "Concat" => new IntrinsicSignature(VerdandiIntrinsicKind.StringConcat, methodName, [new("other", PrimitiveType.Str)], PrimitiveType.Str, true),
            _ => null,
        };

        return signature is not null;
    }

    private static bool TryResolveArrayIntrinsic(NominalType arrayType, string methodName, out IntrinsicSignature? signature)
    {
        var elemType = arrayType.Args.Count >= 2 && arrayType.Args[1].TypeValue is not null
            ? arrayType.Args[1].TypeValue!
            : AnyType.Instance;

        signature = methodName switch
        {
            "Len" or "len" or "length" => new IntrinsicSignature(VerdandiIntrinsicKind.ArrayLen, methodName, [], PrimitiveType.I32, false),
            "get" or "Get" => new IntrinsicSignature(VerdandiIntrinsicKind.ArrayGet, methodName, [new("index", PrimitiveType.I32, AllowAnyInteger: true)], elemType, true),
            "set" or "Set" => new IntrinsicSignature(VerdandiIntrinsicKind.ArraySet, methodName, [new("index", PrimitiveType.I32, AllowAnyInteger: true), new("value", elemType)], NoneType.Instance, false),
            "slice" or "Slice" => new IntrinsicSignature(
                VerdandiIntrinsicKind.ArraySlice,
                methodName,
                [new("start", PrimitiveType.I32, AllowAnyInteger: true), new("length", PrimitiveType.I32, AllowAnyInteger: true)],
                new NominalType("Array", NominalKind.Array, isDeclaredLinear: false, [TypeArg.FromParam("length"), TypeArg.FromType(elemType)]),
                false),
            _ => null,
        };

        return signature is not null;
    }

    private static VerdandiType Unwrap(VerdandiType t) =>
        t switch
        {
            MutType m => Unwrap(m.Inner),
            BorrowType b => Unwrap(b.Inner),
            _ => t,
        };
}
