using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.TypeCheck;
using Verdandi.Interpreter.Ir;

namespace Verdandi.Interpreter.Eval;

internal static class CheckedArithmetic
{
    public static VerdandiValue? CoerceToType(
        VerdandiValue value,
        VerdandiType? targetType,
        TextSpan span,
        out RuntimeEffect? effect)
    {
        effect = null;
        if (targetType is null or AnyType)
        {
            return value;
        }

        if (targetType is MutType mt)
        {
            targetType = mt.Inner;
        }

        if (targetType is PrimitiveType pt)
        {
            if (pt.IsSignedInt && value is IntValue iv)
            {
                if (iv.IntType.Equals(pt))
                {
                    return iv;
                }

                if (!IntValue.IsInRange(iv.Value, pt))
                {
                    effect = RuntimeEffect.Overflow(
                        string.Format(CultureInfo.InvariantCulture, "Value {0} overflows '{1}'.", iv.Value, pt.Name),
                        span);
                    return null;
                }

                return new IntValue(iv.Value, pt);
            }

            if (pt.IsUnsignedInt && value is IntValue siv)
            {
                if (siv.Value < 0 || !UIntValue.IsInRange((ulong)siv.Value, pt))
                {
                    effect = RuntimeEffect.Overflow(
                        string.Format(CultureInfo.InvariantCulture, "Value {0} overflows '{1}'.", siv.Value, pt.Name),
                        span);
                    return null;
                }

                return new UIntValue((ulong)siv.Value, pt);
            }

            if (pt.IsUnsignedInt && value is UIntValue uv)
            {
                if (uv.IntType.Equals(pt))
                {
                    return uv;
                }

                if (!UIntValue.IsInRange(uv.Value, pt))
                {
                    effect = RuntimeEffect.Overflow(
                        string.Format(CultureInfo.InvariantCulture, "Value {0} overflows '{1}'.", uv.Value, pt.Name),
                        span);
                    return null;
                }

                return new UIntValue(uv.Value, pt);
            }

            if (pt.IsFloat && value is FloatValue fv)
            {
                return fv.FloatType.Equals(pt) ? fv : new FloatValue(fv.Value, pt);
            }
        }

        return value;
    }

    public static VerdandiValue? EvaluateUnary(
        UnaryOp op,
        VerdandiValue operand,
        TextSpan span,
        out RuntimeEffect? effect,
        out string? error)
    {
        effect = null;
        error = null;

        if (op == UnaryOp.Not)
        {
            if (operand is BoolValue bv)
            {
                return BoolValue.From(!bv.Value);
            }

            error = $"Unary 'not' requires bool operand, got '{operand.RuntimeType.CanonicalKey}'.";
            return null;
        }

        switch (operand)
        {
            case IntValue iv:
                {
                    var min = IntValue.MinValueFor(iv.IntType);
                    if (iv.Value == min)
                    {
                        effect = RuntimeEffect.Overflow(
                            string.Format(CultureInfo.InvariantCulture, "Negation of minimum '{0}' value {1} overflows.", iv.IntType.Name, iv.Value),
                            span);
                        return null;
                    }

                    return new IntValue(-iv.Value, iv.IntType);
                }

            case FloatValue fv:
                return new FloatValue(-fv.Value, fv.FloatType);

            default:
                error = $"Unary '-' requires signed numeric operand, got '{operand.RuntimeType.CanonicalKey}'.";
                return null;
        }
    }

    public static VerdandiValue? EvaluateBinary(
        BinaryOp op,
        VerdandiValue left,
        VerdandiValue right,
        TextSpan span,
        out RuntimeEffect? effect,
        out string? error)
    {
        effect = null;
        error = null;

        if (op == BinaryOp.Equal)
        {
            return BoolValue.From(ValuesEqualNumericAware(left, right));
        }

        if (op == BinaryOp.NotEqual)
        {
            return BoolValue.From(!ValuesEqualNumericAware(left, right));
        }

        if (op is BinaryOp.Less or BinaryOp.LessEqual or BinaryOp.Greater or BinaryOp.GreaterEqual)
        {
            return EvaluateComparison(op, left, right, out error);
        }

        if (left is IntValue li && right is IntValue ri)
        {
            return EvaluateSignedIntOp(op, li.Value, ri.Value, li.IntType, span, out effect);
        }

        if (left is UIntValue lu && right is UIntValue ru)
        {
            return EvaluateUnsignedIntOp(op, lu.Value, ru.Value, lu.IntType, span, out effect);
        }

        if (left is FloatValue lf && right is FloatValue rf)
        {
            return EvaluateFloatOp(op, lf.Value, rf.Value, lf.FloatType);
        }

        error = $"Operator '{op}' not supported for '{left.RuntimeType.CanonicalKey}' and '{right.RuntimeType.CanonicalKey}'.";
        return null;
    }

    private static bool ValuesEqualNumericAware(VerdandiValue left, VerdandiValue right)
    {
        if (left is IntValue li && right is IntValue ri)
        {
            return li.Value == ri.Value;
        }

        if (left is UIntValue lu && right is UIntValue ru)
        {
            return lu.Value == ru.Value;
        }

        if (left is FloatValue lf && right is FloatValue rf)
        {
            return lf.Value == rf.Value;
        }

        return left.ValueEquals(right);
    }

    private static BoolValue? EvaluateComparison(
        BinaryOp op,
        VerdandiValue left,
        VerdandiValue right,
        out string? error)
    {
        error = null;
        int cmp;
        if (left is IntValue li && right is IntValue ri)
        {
            cmp = li.Value.CompareTo(ri.Value);
        }
        else if (left is UIntValue lu && right is UIntValue ru)
        {
            cmp = lu.Value.CompareTo(ru.Value);
        }
        else if (left is FloatValue lf && right is FloatValue rf)
        {
            if (double.IsNaN(lf.Value) || double.IsNaN(rf.Value))
            {
                return BoolValue.False;
            }

            cmp = lf.Value.CompareTo(rf.Value);
        }
        else
        {
            error = $"Comparison '{op}' requires numeric operands, got '{left.RuntimeType.CanonicalKey}' and '{right.RuntimeType.CanonicalKey}'.";
            return null;
        }

        return BoolValue.From(op switch
        {
            BinaryOp.Less => cmp < 0,
            BinaryOp.LessEqual => cmp <= 0,
            BinaryOp.Greater => cmp > 0,
            BinaryOp.GreaterEqual => cmp >= 0,
            _ => false,
        });
    }

    private static IntValue? EvaluateSignedIntOp(
        BinaryOp op,
        long a,
        long b,
        PrimitiveType intType,
        TextSpan span,
        out RuntimeEffect? effect)
    {
        effect = null;
        try
        {
            long result;
            switch (op)
            {
                case BinaryOp.Add:
                    result = checked(a + b);
                    break;
                case BinaryOp.Subtract:
                    result = checked(a - b);
                    break;
                case BinaryOp.Multiply:
                    result = checked(a * b);
                    break;
                case BinaryOp.Divide:
                    if (b == 0)
                    {
                        effect = RuntimeEffect.DivByZero($"Integer division by zero on '{intType.Name}'.", span);
                        return null;
                    }

                    if (a == IntValue.MinValueFor(intType) && b == -1)
                    {
                        effect = RuntimeEffect.Overflow($"Signed division overflow on '{intType.Name}' ({a} / -1).", span);
                        return null;
                    }

                    result = a / b;
                    break;
                case BinaryOp.Modulo:
                    if (b == 0)
                    {
                        effect = RuntimeEffect.DivByZero($"Integer modulo by zero on '{intType.Name}'.", span);
                        return null;
                    }

                    if (a == IntValue.MinValueFor(intType) && b == -1)
                    {
                        effect = RuntimeEffect.Overflow($"Signed modulo overflow on '{intType.Name}' ({a} % -1).", span);
                        return null;
                    }

                    result = a % b;
                    break;
                default:
                    return null;
            }

            if (!IntValue.IsInRange(result, intType))
            {
                effect = RuntimeEffect.Overflow(
                    string.Format(CultureInfo.InvariantCulture, "Signed integer overflow in '{0}' ({1} {2} {3}).", intType.Name, a, op, b),
                    span);
                return null;
            }

            return new IntValue(result, intType);
        }
        catch (OverflowException)
        {
            effect = RuntimeEffect.Overflow(
                string.Format(CultureInfo.InvariantCulture, "Signed integer overflow in '{0}' ({1} {2} {3}).", intType.Name, a, op, b),
                span);
            return null;
        }
    }

    private static UIntValue? EvaluateUnsignedIntOp(
        BinaryOp op,
        ulong a,
        ulong b,
        PrimitiveType intType,
        TextSpan span,
        out RuntimeEffect? effect)
    {
        effect = null;
        try
        {
            ulong result;
            switch (op)
            {
                case BinaryOp.Add:
                    result = checked(a + b);
                    break;
                case BinaryOp.Subtract:
                    result = checked(a - b);
                    break;
                case BinaryOp.Multiply:
                    result = checked(a * b);
                    break;
                case BinaryOp.Divide:
                    if (b == 0)
                    {
                        effect = RuntimeEffect.DivByZero($"Unsigned division by zero on '{intType.Name}'.", span);
                        return null;
                    }

                    result = a / b;
                    break;
                case BinaryOp.Modulo:
                    if (b == 0)
                    {
                        effect = RuntimeEffect.DivByZero($"Unsigned modulo by zero on '{intType.Name}'.", span);
                        return null;
                    }

                    result = a % b;
                    break;
                default:
                    return null;
            }

            if (!UIntValue.IsInRange(result, intType))
            {
                effect = RuntimeEffect.Overflow(
                    string.Format(CultureInfo.InvariantCulture, "Unsigned integer overflow in '{0}' ({1} {2} {3}).", intType.Name, a, op, b),
                    span);
                return null;
            }

            return new UIntValue(result, intType);
        }
        catch (OverflowException)
        {
            effect = RuntimeEffect.Overflow(
                string.Format(CultureInfo.InvariantCulture, "Unsigned integer overflow in '{0}' ({1} {2} {3}).", intType.Name, a, op, b),
                span);
            return null;
        }
    }

    private static FloatValue? EvaluateFloatOp(BinaryOp op, double a, double b, PrimitiveType floatType)
    {
        var result = op switch
        {
            BinaryOp.Add => a + b,
            BinaryOp.Subtract => a - b,
            BinaryOp.Multiply => a * b,
            BinaryOp.Divide => a / b,
            BinaryOp.Modulo => a % b,
            _ => double.NaN,
        };
        return new FloatValue(result, floatType);
    }

    public static VerdandiValue? EvaluateNumericIntrinsic(
        VerdandiIntrinsicKind kind,
        VerdandiValue receiver,
        VerdandiValue? arg0,
        out string? error)
    {
        error = null;

        // Conversions work on all integer and float primitives.
        if (kind is >= VerdandiIntrinsicKind.ToI8 and <= VerdandiIntrinsicKind.ToF64)
        {
            return EvaluateNumericConversion(kind, receiver, out error);
        }

        if (receiver is FloatValue rf)
        {
            return EvaluateFloatIntrinsic(kind, rf, arg0, out error);
        }

        if (receiver is IntValue ri)
        {
            return EvaluateIntegerIntrinsic(kind, unchecked((ulong)ri.Value), ri.IntType, arg0, out error);
        }

        if (receiver is UIntValue ru)
        {
            return EvaluateIntegerIntrinsic(kind, ru.Value, ru.IntType, arg0, out error);
        }

        error = $"Intrinsic '{kind}' is not supported on '{receiver.RuntimeType.CanonicalKey}'.";
        return null;
    }

    private static VerdandiValue? EvaluateNumericConversion(
        VerdandiIntrinsicKind kind,
        VerdandiValue receiver,
        out string? error)
    {
        error = null;
        if (receiver is FloatValue fv)
        {
            var d = fv.Value;
            return kind switch
            {
                VerdandiIntrinsicKind.ToI8 => new IntValue(SaturateFloatToSigned(d, sbyte.MinValue, sbyte.MaxValue), PrimitiveType.I8),
                VerdandiIntrinsicKind.ToI16 => new IntValue(SaturateFloatToSigned(d, short.MinValue, short.MaxValue), PrimitiveType.I16),
                VerdandiIntrinsicKind.ToI32 => new IntValue(SaturateFloatToSigned(d, int.MinValue, int.MaxValue), PrimitiveType.I32),
                VerdandiIntrinsicKind.ToI64 => new IntValue(SaturateFloatToInt64(d), PrimitiveType.I64),
                VerdandiIntrinsicKind.ToU8 => new UIntValue(SaturateFloatToUnsigned(d, byte.MaxValue), PrimitiveType.U8),
                VerdandiIntrinsicKind.ToU16 => new UIntValue(SaturateFloatToUnsigned(d, ushort.MaxValue), PrimitiveType.U16),
                VerdandiIntrinsicKind.ToU32 => new UIntValue(SaturateFloatToUnsigned(d, uint.MaxValue), PrimitiveType.U32),
                VerdandiIntrinsicKind.ToU64 => new UIntValue(SaturateFloatToUInt64(d), PrimitiveType.U64),
                VerdandiIntrinsicKind.ToF32 => new FloatValue((float)d, PrimitiveType.F32),
                VerdandiIntrinsicKind.ToF64 => new FloatValue(d, PrimitiveType.F64),
                _ => null,
            };
        }

        if (receiver is IntValue iv)
        {
            var s = iv.Value;
            return kind switch
            {
                VerdandiIntrinsicKind.ToI8 => new IntValue(unchecked((sbyte)s), PrimitiveType.I8),
                VerdandiIntrinsicKind.ToI16 => new IntValue(unchecked((short)s), PrimitiveType.I16),
                VerdandiIntrinsicKind.ToI32 => new IntValue(unchecked((int)s), PrimitiveType.I32),
                VerdandiIntrinsicKind.ToI64 => new IntValue(s, PrimitiveType.I64),
                VerdandiIntrinsicKind.ToU8 => new UIntValue(unchecked((byte)s), PrimitiveType.U8),
                VerdandiIntrinsicKind.ToU16 => new UIntValue(unchecked((ushort)s), PrimitiveType.U16),
                VerdandiIntrinsicKind.ToU32 => new UIntValue(unchecked((uint)s), PrimitiveType.U32),
                VerdandiIntrinsicKind.ToU64 => new UIntValue(unchecked((ulong)s), PrimitiveType.U64),
                VerdandiIntrinsicKind.ToF32 => new FloatValue((float)s, PrimitiveType.F32),
                VerdandiIntrinsicKind.ToF64 => new FloatValue(s, PrimitiveType.F64),
                _ => null,
            };
        }

        if (receiver is UIntValue uv)
        {
            var u = uv.Value;
            return kind switch
            {
                VerdandiIntrinsicKind.ToI8 => new IntValue(unchecked((sbyte)u), PrimitiveType.I8),
                VerdandiIntrinsicKind.ToI16 => new IntValue(unchecked((short)u), PrimitiveType.I16),
                VerdandiIntrinsicKind.ToI32 => new IntValue(unchecked((int)u), PrimitiveType.I32),
                VerdandiIntrinsicKind.ToI64 => new IntValue(unchecked((long)u), PrimitiveType.I64),
                VerdandiIntrinsicKind.ToU8 => new UIntValue(unchecked((byte)u), PrimitiveType.U8),
                VerdandiIntrinsicKind.ToU16 => new UIntValue(unchecked((ushort)u), PrimitiveType.U16),
                VerdandiIntrinsicKind.ToU32 => new UIntValue(unchecked((uint)u), PrimitiveType.U32),
                VerdandiIntrinsicKind.ToU64 => new UIntValue(u, PrimitiveType.U64),
                VerdandiIntrinsicKind.ToF32 => new FloatValue((float)u, PrimitiveType.F32),
                VerdandiIntrinsicKind.ToF64 => new FloatValue(u, PrimitiveType.F64),
                _ => null,
            };
        }

        error = $"Cannot convert '{receiver.RuntimeType.CanonicalKey}' via '{kind}'.";
        return null;
    }

    private static FloatValue? EvaluateFloatIntrinsic(
        VerdandiIntrinsicKind kind,
        FloatValue recv,
        VerdandiValue? arg0,
        out string? error)
    {
        error = null;
        var isF32 = recv.FloatType == PrimitiveType.F32;

        switch (kind)
        {
            case VerdandiIntrinsicKind.Sqrt:
                return new FloatValue(isF32 ? MathF.Sqrt((float)recv.Value) : Math.Sqrt(recv.Value), recv.FloatType);
            case VerdandiIntrinsicKind.Abs:
                return new FloatValue(isF32 ? MathF.Abs((float)recv.Value) : Math.Abs(recv.Value), recv.FloatType);
            case VerdandiIntrinsicKind.Floor:
                return new FloatValue(isF32 ? MathF.Floor((float)recv.Value) : Math.Floor(recv.Value), recv.FloatType);
            case VerdandiIntrinsicKind.Ceil:
                return new FloatValue(isF32 ? MathF.Ceiling((float)recv.Value) : Math.Ceiling(recv.Value), recv.FloatType);
            case VerdandiIntrinsicKind.Min:
                if (arg0 is not FloatValue minOther)
                {
                    error = "Float Min requires float operand.";
                    return null;
                }

                return new FloatValue(isF32 ? MathF.Min((float)recv.Value, (float)minOther.Value) : Math.Min(recv.Value, minOther.Value), recv.FloatType);
            case VerdandiIntrinsicKind.Max:
                if (arg0 is not FloatValue maxOther)
                {
                    error = "Float Max requires float operand.";
                    return null;
                }

                return new FloatValue(isF32 ? MathF.Max((float)recv.Value, (float)maxOther.Value) : Math.Max(recv.Value, maxOther.Value), recv.FloatType);
            default:
                error = $"Unsupported float intrinsic '{kind}'.";
                return null;
        }
    }

    private static VerdandiValue? EvaluateIntegerIntrinsic(
        VerdandiIntrinsicKind kind,
        ulong rawA,
        PrimitiveType intType,
        VerdandiValue? arg0,
        out string? error)
    {
        error = null;
        var width = GetBitWidth(intType);
        var mask = width == 64 ? ulong.MaxValue : (1UL << width) - 1UL;
        var ua = rawA & mask;

        ulong ExtractArgBits(VerdandiValue? v, out bool ok)
        {
            switch (v)
            {
                case UIntValue uv:
                    ok = true;
                    return uv.Value;
                case IntValue iv:
                    ok = true;
                    return unchecked((ulong)iv.Value);
                default:
                    ok = false;
                    return 0;
            }
        }

        VerdandiValue BoxResult(ulong bits)
        {
            var masked = bits & mask;
            if (intType.IsUnsignedInt)
            {
                return new UIntValue(masked, intType);
            }

            var signed = width switch
            {
                8 => (long)(sbyte)(byte)masked,
                16 => (short)(ushort)masked,
                32 => (int)(uint)masked,
                _ => unchecked((long)masked),
            };
            return new IntValue(signed, intType);
        }

        switch (kind)
        {
            case VerdandiIntrinsicKind.BitNot:
                return BoxResult(~ua);

            case VerdandiIntrinsicKind.Clz:
                {
                    var leading = width switch
                    {
                        8 => (uint)(BitOperations.LeadingZeroCount((uint)(byte)ua) - 24),
                        16 => (uint)(BitOperations.LeadingZeroCount((uint)(ushort)ua) - 16),
                        32 => (uint)BitOperations.LeadingZeroCount((uint)ua),
                        _ => (uint)BitOperations.LeadingZeroCount(ua),
                    };
                    return new UIntValue(leading, PrimitiveType.U32);
                }

            case VerdandiIntrinsicKind.Ctz:
                {
                    var trailing = ua == 0
                        ? (uint)width
                        : width switch
                        {
                            8 => (uint)Math.Min(8, BitOperations.TrailingZeroCount((uint)(byte)ua)),
                            16 => (uint)Math.Min(16, BitOperations.TrailingZeroCount((uint)(ushort)ua)),
                            32 => (uint)BitOperations.TrailingZeroCount((uint)ua),
                            _ => (uint)BitOperations.TrailingZeroCount(ua),
                        };
                    return new UIntValue(trailing, PrimitiveType.U32);
                }

            case VerdandiIntrinsicKind.Popcnt:
                return new UIntValue((uint)BitOperations.PopCount(ua), PrimitiveType.U32);

            case VerdandiIntrinsicKind.Bswap:
                {
                    var swapped = width switch
                    {
                        8 => ua,
                        16 => BinaryPrimitives.ReverseEndianness((ushort)ua),
                        32 => BinaryPrimitives.ReverseEndianness((uint)ua),
                        _ => BinaryPrimitives.ReverseEndianness(ua),
                    };
                    return BoxResult(swapped);
                }

            case VerdandiIntrinsicKind.BitAnd:
            case VerdandiIntrinsicKind.BitOr:
            case VerdandiIntrinsicKind.BitXor:
            case VerdandiIntrinsicKind.Shl:
            case VerdandiIntrinsicKind.Shr:
            case VerdandiIntrinsicKind.Sar:
            case VerdandiIntrinsicKind.Rotl:
            case VerdandiIntrinsicKind.Rotr:
            case VerdandiIntrinsicKind.AddWrap:
            case VerdandiIntrinsicKind.SubWrap:
            case VerdandiIntrinsicKind.MulWrap:
            case VerdandiIntrinsicKind.AddSat:
            case VerdandiIntrinsicKind.SubSat:
            case VerdandiIntrinsicKind.MulSat:
                {
                    var rawB = ExtractArgBits(arg0, out var ok);
                    if (!ok)
                    {
                        error = $"Intrinsic '{kind}' requires an integer operand.";
                        return null;
                    }

                    var ub = rawB & mask;
                    var shift = (int)(rawB & (ulong)(width - 1));

                    switch (kind)
                    {
                        case VerdandiIntrinsicKind.BitAnd:
                            return BoxResult(ua & ub);
                        case VerdandiIntrinsicKind.BitOr:
                            return BoxResult(ua | ub);
                        case VerdandiIntrinsicKind.BitXor:
                            return BoxResult(ua ^ ub);
                        case VerdandiIntrinsicKind.Shl:
                            return BoxResult(ua << shift);
                        case VerdandiIntrinsicKind.Shr:
                            return BoxResult(ua >> shift);
                        case VerdandiIntrinsicKind.Sar:
                            {
                                var signedA = SignExtendToInt64(ua, width);
                                return BoxResult(unchecked((ulong)(signedA >> shift)));
                            }

                        case VerdandiIntrinsicKind.Rotl:
                            return BoxResult(shift == 0 ? ua : (ua << shift) | (ua >> (width - shift)));
                        case VerdandiIntrinsicKind.Rotr:
                            return BoxResult(shift == 0 ? ua : (ua >> shift) | (ua << (width - shift)));
                        case VerdandiIntrinsicKind.AddWrap:
                            return BoxResult(unchecked(ua + ub));
                        case VerdandiIntrinsicKind.SubWrap:
                            return BoxResult(unchecked(ua - ub));
                        case VerdandiIntrinsicKind.MulWrap:
                            return BoxResult(unchecked(ua * ub));
                        case VerdandiIntrinsicKind.AddSat:
                        case VerdandiIntrinsicKind.SubSat:
                        case VerdandiIntrinsicKind.MulSat:
                            return EvaluateSaturatingOp(kind, ua, ub, intType, width);
                    }

                    break;
                }
        }

        error = $"Unsupported integer intrinsic '{kind}'.";
        return null;
    }

    private static VerdandiValue EvaluateSaturatingOp(
        VerdandiIntrinsicKind kind,
        ulong ua,
        ulong ub,
        PrimitiveType intType,
        int width)
    {
        if (intType.IsUnsignedInt)
        {
            var maxVal = width == 64 ? ulong.MaxValue : (1UL << width) - 1UL;
            ulong res = kind switch
            {
                VerdandiIntrinsicKind.AddSat => (UInt128)ua + ub > maxVal ? maxVal : ua + ub,
                VerdandiIntrinsicKind.SubSat => ua >= ub ? ua - ub : 0UL,
                VerdandiIntrinsicKind.MulSat => (UInt128)ua * ub > maxVal ? maxVal : ua * ub,
                _ => 0UL,
            };
            return new UIntValue(res, intType);
        }

        var sa = SignExtendToInt64(ua, width);
        var sb = SignExtendToInt64(ub, width);
        var minSigned = IntValue.MinValueFor(intType);
        var maxSigned = width switch
        {
            8 => (long)sbyte.MaxValue,
            16 => short.MaxValue,
            32 => int.MaxValue,
            _ => long.MaxValue,
        };

        Int128 wide = kind switch
        {
            VerdandiIntrinsicKind.AddSat => (Int128)sa + sb,
            VerdandiIntrinsicKind.SubSat => (Int128)sa - sb,
            VerdandiIntrinsicKind.MulSat => (Int128)sa * sb,
            _ => 0,
        };

        long clamped = wide < minSigned ? minSigned : wide > maxSigned ? maxSigned : (long)wide;
        return new IntValue(clamped, intType);
    }

    private static int GetBitWidth(PrimitiveType intType) => intType.Name switch
    {
        "i8" or "u8" => 8,
        "i16" or "u16" => 16,
        "i32" or "u32" => 32,
        _ => 64,
    };

    private static long SaturateFloatToInt64(double d)
    {
        if (double.IsNaN(d))
        {
            return 0L;
        }

        if (d <= -9223372036854775808.0)
        {
            return long.MinValue;
        }

        if (d >= 9223372036854775808.0)
        {
            return long.MaxValue;
        }

        return (long)Math.Truncate(d);
    }

    private static long SaturateFloatToSigned(double d, long minVal, long maxVal)
    {
        var i64 = SaturateFloatToInt64(d);
        return i64 < minVal ? minVal : i64 > maxVal ? maxVal : i64;
    }

    private static ulong SaturateFloatToUInt64(double d)
    {
        if (double.IsNaN(d) || d <= 0.0)
        {
            return 0UL;
        }

        if (d >= 18446744073709551616.0)
        {
            return ulong.MaxValue;
        }

        return (ulong)Math.Truncate(d);
    }

    private static ulong SaturateFloatToUnsigned(double d, ulong maxVal)
    {
        var u64 = SaturateFloatToUInt64(d);
        return u64 > maxVal ? maxVal : u64;
    }

    private static long SignExtendToInt64(ulong bits, int width) => width switch
    {
        8 => (sbyte)(byte)bits,
        16 => (short)(ushort)bits,
        32 => (int)(uint)bits,
        _ => unchecked((long)bits),
    };
}
