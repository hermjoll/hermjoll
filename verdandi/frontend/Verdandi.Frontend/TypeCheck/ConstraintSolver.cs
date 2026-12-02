using Verdandi.Frontend.Parser;

namespace Verdandi.Frontend.TypeCheck;

public enum NeedsCheckStatus
{
    StaticallyDischarged,
    RuntimeCheckRequired,
}

public sealed record NeedsCheckAnnotation(
    string TargetName,
    Expr Predicate,
    NeedsCheckStatus Status,
    Lexer.TextSpan CallSiteSpan);

/// <summary>
/// Decidable linear-arithmetic constraint environment for statically discharging
/// Verdandi `needs` preconditions and struct invariants.
/// </summary>
public sealed class ConstraintEnvironment
{
    private readonly Dictionary<string, long> _lowerBounds;
    private readonly Dictionary<string, long> _upperBounds;
    // Encodes `a - b <= c`
    private readonly Dictionary<(string Left, string Right), long> _diffBounds;
    // Encodes `a + b <= c` (symbolic upper bound)
    private readonly HashSet<(string A, string B, string Upper)> _sumUpperBounds;

    public ConstraintEnvironment()
    {
        _lowerBounds = new Dictionary<string, long>(StringComparer.Ordinal);
        _upperBounds = new Dictionary<string, long>(StringComparer.Ordinal);
        _diffBounds = new Dictionary<(string, string), long>();
        _sumUpperBounds = [];
    }

    private ConstraintEnvironment(
        Dictionary<string, long> lower,
        Dictionary<string, long> upper,
        Dictionary<(string, string), long> diff,
        HashSet<(string, string, string)> sum)
    {
        _lowerBounds = new Dictionary<string, long>(lower, StringComparer.Ordinal);
        _upperBounds = new Dictionary<string, long>(upper, StringComparer.Ordinal);
        _diffBounds = new Dictionary<(string, string), long>(diff);
        _sumUpperBounds = [.. sum];
    }

    public ConstraintEnvironment Clone() =>
        new(_lowerBounds, _upperBounds, _diffBounds, _sumUpperBounds);

    public void AssumeLowerBound(string variable, long minValue)
    {
        if (!_lowerBounds.TryGetValue(variable, out var current) || minValue > current)
        {
            _lowerBounds[variable] = minValue;
        }
    }

    public void AssumeUpperBound(string variable, long maxValue)
    {
        if (!_upperBounds.TryGetValue(variable, out var current) || maxValue < current)
        {
            _upperBounds[variable] = maxValue;
        }
    }

    public void AssumeEqualConst(string variable, long value)
    {
        AssumeLowerBound(variable, value);
        AssumeUpperBound(variable, value);
    }

    public void AssumeDiffBound(string left, string right, long maxDiff)
    {
        var key = (left, right);
        if (!_diffBounds.TryGetValue(key, out var current) || maxDiff < current)
        {
            _diffBounds[key] = maxDiff;
        }
    }

    public void Assume(Expr predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        switch (predicate)
        {
            case BinaryExpr { Op: BinaryOp.And } andExpr:
                Assume(andExpr.Left);
                Assume(andExpr.Right);
                return;
            case UnaryExpr { Op: UnaryOp.Not } notExpr:
                AssumeNegated(notExpr.Operand);
                return;
            case BinaryExpr bin:
                AssumeComparison(bin.Op, bin.Left, bin.Right);
                return;
        }
    }

    public void AssumeNegated(Expr predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        switch (predicate)
        {
            case UnaryExpr { Op: UnaryOp.Not } notExpr:
                Assume(notExpr.Operand);
                return;
            case BinaryExpr bin:
                var negated = NegateComparison(bin.Op);
                if (negated.HasValue)
                {
                    AssumeComparison(negated.Value, bin.Left, bin.Right);
                }

                return;
        }
    }

    public bool TryProve(Expr predicate, IReadOnlyDictionary<string, Expr>? substitutions = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var expr = substitutions is not null ? Substitute(predicate, substitutions) : predicate;

        switch (expr)
        {
            case BoolLiteralExpr b:
                return b.Value;
            case BinaryExpr { Op: BinaryOp.And } andExpr:
                return TryProve(andExpr.Left) && TryProve(andExpr.Right);
            case BinaryExpr { Op: BinaryOp.Or } orExpr:
                return TryProve(orExpr.Left) || TryProve(orExpr.Right);
            case BinaryExpr bin:
                return TryProveComparison(bin.Op, bin.Left, bin.Right);
            default:
                return false;
        }
    }

    private void AssumeComparison(BinaryOp op, Expr left, Expr right)
    {
        // Sum bound: (a + b) <= c
        if (op == BinaryOp.LessEqual && left is BinaryExpr { Op: BinaryOp.Add, Left: IdentExpr a, Right: IdentExpr b } && right is IdentExpr c)
        {
            _sumUpperBounds.Add((a.Name, b.Name, c.Name));
            _sumUpperBounds.Add((b.Name, a.Name, c.Name));
            return;
        }

        // Variable vs constant
        if (left is IdentExpr lv && TryEvalConst(right, out var rc))
        {
            ApplyVarConst(op, lv.Name, rc);
            return;
        }

        if (TryEvalConst(left, out var lc) && right is IdentExpr rv)
        {
            var flipped = FlipComparison(op);
            if (flipped.HasValue)
            {
                ApplyVarConst(flipped.Value, rv.Name, lc);
            }

            return;
        }

        // Variable vs variable
        if (left is IdentExpr lvar && right is IdentExpr rvar)
        {
            switch (op)
            {
                case BinaryOp.Less:
                    AssumeDiffBound(lvar.Name, rvar.Name, -1);
                    break;
                case BinaryOp.LessEqual:
                    AssumeDiffBound(lvar.Name, rvar.Name, 0);
                    break;
                case BinaryOp.Greater:
                    AssumeDiffBound(rvar.Name, lvar.Name, -1);
                    break;
                case BinaryOp.GreaterEqual:
                    AssumeDiffBound(rvar.Name, lvar.Name, 0);
                    break;
                case BinaryOp.Equal:
                    AssumeDiffBound(lvar.Name, rvar.Name, 0);
                    AssumeDiffBound(rvar.Name, lvar.Name, 0);
                    break;
            }
        }
    }

    private void ApplyVarConst(BinaryOp op, string varName, long c)
    {
        switch (op)
        {
            case BinaryOp.GreaterEqual:
                AssumeLowerBound(varName, c);
                break;
            case BinaryOp.Greater:
                if (c < long.MaxValue)
                {
                    AssumeLowerBound(varName, c + 1);
                }

                break;
            case BinaryOp.LessEqual:
                AssumeUpperBound(varName, c);
                break;
            case BinaryOp.Less:
                if (c > long.MinValue)
                {
                    AssumeUpperBound(varName, c - 1);
                }

                break;
            case BinaryOp.Equal:
                AssumeEqualConst(varName, c);
                break;
        }
    }

    private bool TryProveComparison(BinaryOp op, Expr left, Expr right)
    {
        // Constant vs constant
        if (TryEvalConst(left, out var lc) && TryEvalConst(right, out var rc))
        {
            return EvalConstComparison(op, lc, rc);
        }

        // Sum bound: (a + b) <= c
        if (op == BinaryOp.LessEqual && left is BinaryExpr { Op: BinaryOp.Add, Left: IdentExpr a, Right: IdentExpr b } && right is IdentExpr c)
        {
            if (_sumUpperBounds.Contains((a.Name, b.Name, c.Name)))
            {
                return true;
            }
        }

        // Interval arithmetic fallback: compute [min, max] of left and right using Int128 to prevent overflow.
        if (TryGetBounds(left, out var lMin, out var lMax) && TryGetBounds(right, out var rMin, out var rMax))
        {
            var intervalProved = op switch
            {
                BinaryOp.Less => lMax.HasValue && rMin.HasValue && lMax.Value < rMin.Value,
                BinaryOp.LessEqual => lMax.HasValue && rMin.HasValue && lMax.Value <= rMin.Value,
                BinaryOp.Greater => lMin.HasValue && rMax.HasValue && lMin.Value > rMax.Value,
                BinaryOp.GreaterEqual => lMin.HasValue && rMax.HasValue && lMin.Value >= rMax.Value,
                BinaryOp.Equal => lMin.HasValue && lMax.HasValue && rMin.HasValue && rMax.HasValue
                    && lMin.Value == lMax.Value && rMin.Value == rMax.Value && lMin.Value == rMin.Value,
                BinaryOp.NotEqual => (lMax.HasValue && rMin.HasValue && lMax.Value < rMin.Value)
                    || (lMin.HasValue && rMax.HasValue && lMin.Value > rMax.Value),
                _ => false,
            };
            if (intervalProved)
            {
                return true;
            }
        }

        // Difference bounds: var vs var
        if (left is IdentExpr lv && right is IdentExpr rv)
        {
            if (string.Equals(lv.Name, rv.Name, StringComparison.Ordinal))
            {
                return op is BinaryOp.Equal or BinaryOp.LessEqual or BinaryOp.GreaterEqual;
            }

            return op switch
            {
                BinaryOp.Less => TryGetDiffUpperBound(lv.Name, rv.Name, out var d1) && d1 <= -1,
                BinaryOp.LessEqual => TryGetDiffUpperBound(lv.Name, rv.Name, out var d2) && d2 <= 0,
                BinaryOp.Greater => TryGetDiffUpperBound(rv.Name, lv.Name, out var d3) && d3 <= -1,
                BinaryOp.GreaterEqual => TryGetDiffUpperBound(rv.Name, lv.Name, out var d4) && d4 <= 0,
                BinaryOp.Equal => TryGetDiffUpperBound(lv.Name, rv.Name, out var d5) && d5 <= 0
                    && TryGetDiffUpperBound(rv.Name, lv.Name, out var d6) && d6 <= 0,
                _ => false,
            };
        }

        return false;
    }

    private bool TryGetDiffUpperBound(string a, string b, out long bound)
    {
        if (_diffBounds.TryGetValue((a, b), out bound))
        {
            return true;
        }

        // One-hop transitivity: a - k <= c1 and k - b <= c2 => a - b <= c1 + c2
        foreach (var kv in _diffBounds)
        {
            if (string.Equals(kv.Key.Left, a, StringComparison.Ordinal)
                && _diffBounds.TryGetValue((kv.Key.Right, b), out var second))
            {
                bound = kv.Value + second;
                return true;
            }
        }

        bound = 0;
        return false;
    }

    private bool TryGetBounds(Expr expr, out Int128? min, out Int128? max)
    {
        if (TryEvalConst(expr, out var c))
        {
            min = c;
            max = c;
            return true;
        }

        if (expr is IdentExpr id)
        {
            var hasLo = _lowerBounds.TryGetValue(id.Name, out var lo);
            var hasHi = _upperBounds.TryGetValue(id.Name, out var hi);
            if (hasLo || hasHi)
            {
                min = hasLo ? lo : null;
                max = hasHi ? hi : null;
                return true;
            }
        }

        if (expr is BinaryExpr { Op: BinaryOp.Add } add
            && TryGetBounds(add.Left, out var lMin, out var lMax)
            && TryGetBounds(add.Right, out var rMin, out var rMax))
        {
            try
            {
                min = lMin.HasValue && rMin.HasValue ? checked(lMin.Value + rMin.Value) : null;
                max = lMax.HasValue && rMax.HasValue ? checked(lMax.Value + rMax.Value) : null;
                return min.HasValue || max.HasValue;
            }
            catch (OverflowException)
            {
                min = null;
                max = null;
                return false;
            }
        }

        min = null;
        max = null;
        return false;
    }

    private static bool TryEvalConst(Expr expr, out long value)
    {
        try
        {
            switch (expr)
            {
                case IntLiteralExpr i:
                    value = i.Value;
                    return true;
                case UnaryExpr { Op: UnaryOp.Negate } u when TryEvalConst(u.Operand, out var inner):
                    value = checked(-inner);
                    return true;
                case BinaryExpr bin when TryEvalConst(bin.Left, out var l) && TryEvalConst(bin.Right, out var r):
                    switch (bin.Op)
                    {
                        case BinaryOp.Add:
                            value = checked(l + r);
                            return true;
                        case BinaryOp.Subtract:
                            value = checked(l - r);
                            return true;
                        case BinaryOp.Multiply:
                            value = checked(l * r);
                            return true;
                    }

                    break;
            }
        }
        catch (OverflowException)
        {
            value = 0;
            return false;
        }

        value = 0;
        return false;
    }

    private static bool EvalConstComparison(BinaryOp op, long l, long r) =>
        op switch
        {
            BinaryOp.Equal => l == r,
            BinaryOp.NotEqual => l != r,
            BinaryOp.Less => l < r,
            BinaryOp.LessEqual => l <= r,
            BinaryOp.Greater => l > r,
            BinaryOp.GreaterEqual => l >= r,
            _ => false,
        };

    private static BinaryOp? NegateComparison(BinaryOp op) =>
        op switch
        {
            BinaryOp.Equal => BinaryOp.NotEqual,
            BinaryOp.NotEqual => BinaryOp.Equal,
            BinaryOp.Less => BinaryOp.GreaterEqual,
            BinaryOp.LessEqual => BinaryOp.Greater,
            BinaryOp.Greater => BinaryOp.LessEqual,
            BinaryOp.GreaterEqual => BinaryOp.Less,
            _ => null,
        };

    private static BinaryOp? FlipComparison(BinaryOp op) =>
        op switch
        {
            BinaryOp.Less => BinaryOp.Greater,
            BinaryOp.LessEqual => BinaryOp.GreaterEqual,
            BinaryOp.Greater => BinaryOp.Less,
            BinaryOp.GreaterEqual => BinaryOp.LessEqual,
            BinaryOp.Equal => BinaryOp.Equal,
            BinaryOp.NotEqual => BinaryOp.NotEqual,
            _ => null,
        };

    private static Expr Substitute(Expr expr, IReadOnlyDictionary<string, Expr> subs) =>
        expr switch
        {
            IdentExpr id when subs.TryGetValue(id.Name, out var rep) => rep,
            UnaryExpr u => u with { Operand = Substitute(u.Operand, subs) },
            BinaryExpr b => b with { Left = Substitute(b.Left, subs), Right = Substitute(b.Right, subs) },
            _ => expr,
        };
}
