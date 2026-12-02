using System.Globalization;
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
}
