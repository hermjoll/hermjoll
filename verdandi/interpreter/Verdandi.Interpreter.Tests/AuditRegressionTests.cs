using Verdandi.Frontend.TypeCheck;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Xunit;

namespace Verdandi.Interpreter.Tests;

/// <summary>
/// Regression tests for the 5 evaluator bugs identified during the R1-03 audit.
/// </summary>
public sealed class AuditRegressionTests
{
    [Fact]
    public void Bug1_CopiedFreeMutableStructsAndArrays_DeepCloneWithoutAliasing()
    {
        const string source = """
            struct Box
            has
                v : i32 = 0
            end

            func MutateByValue
                b : mut Box
            yields i32
                b.v = 999
                ret b.v
            end

            func Main yields (i32, i32, i32, Any, Any, Any, Any, Any)
                // 1. Copy via `let` binding
                let a = mut Box with v = 10 end
                let b = a
                b.v = 20

                // 2. Copy via by-value parameter
                let mutatedParam = MutateByValue(b = a)

                // 3. Copy via `Array(length, fill)`
                let seed = mut Box with v = 7 end
                let arr = Array(length = 2, fill = seed)
                seed.v = 55
                let first = arr.get(index = 0)
                let second = arr.get(index = 1)

                // 4. Copy via `Array` let binding
                let nums1 = Array(length = 2, fill = 1)
                let nums2 = nums1
                nums2.set(index = 0, value = 42)

                // 5. `freeze` must not freeze original unconsumed binding
                let orig = mut Box with v = 5 end
                let frozen = freeze(value = orig)
                orig.v = 8

                ret (a.v, b.v, mutatedParam, first.v, second.v, nums1.get(index = 0), nums2.get(index = 0), frozen.v)
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(10, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(20, Assert.IsType<IntValue>(tup.Elements[1]).Value);
        Assert.Equal(999, Assert.IsType<IntValue>(tup.Elements[2]).Value);
        Assert.Equal(7, Assert.IsType<IntValue>(tup.Elements[3]).Value);
        Assert.Equal(7, Assert.IsType<IntValue>(tup.Elements[4]).Value);
        Assert.Equal(1, Assert.IsType<IntValue>(tup.Elements[5]).Value);
        Assert.Equal(42, Assert.IsType<IntValue>(tup.Elements[6]).Value);
        Assert.Equal(5, Assert.IsType<IntValue>(tup.Elements[7]).Value);

        // Also verify `Array(length = 2, fill = seed)` produces distinct element instances (no element-to-element aliasing).
        const string distinctElemSource = """
            struct Box
            has
                v : i32 = 0
            end

            func Main yields Any
                let seed = mut Box with v = 7 end
                ret Array(length = 2, fill = seed)
            end
            """;
        var arrRes = VerdandiInterpreter.CompileAndRun(distinctElemSource);
        Assert.True(arrRes.Succeeded, arrRes.ToCanonicalOutcome());
        var arrVal = Assert.IsType<ArrayValue>(arrRes.Value);
        var e0 = Assert.IsType<StructValue>(arrVal.GetAt(0));
        var e1 = Assert.IsType<StructValue>(arrVal.GetAt(1));
        Assert.NotSame(e0, e1);
        Assert.True(e0.TrySetField("v", new IntValue(99, PrimitiveType.I32)));
        Assert.Equal(7, Assert.IsType<IntValue>(e1.Fields["v"]).Value);
    }

    [Fact]
    public void Bug2_HandleBindsEffectArgumentsByNameAndDeclaredOrderFallback()
    {
        const string source = """
            effect ParseErr
            has
                op Fail
                    code : i32
                    line : i32
                yields Never
            end

            func TriggerSwappedArgs yields i32
            does ParseErr
                perform ParseErr.Fail(line = 10, code = 422)
            end

            func Main yields (i32, i32)
                // Reversed handler param names must bind by name: line=10, code=422
                let byName = handle
                    perform ParseErr.Fail(code = 422, line = 10)
                on ParseErr.Fail(line, code) then
                    ret (code * 100) + line
                end

                // Renamed handler params must bind in declared op parameter order: c=422, l=10
                let byDeclaredOrder = handle
                    TriggerSwappedArgs()
                on ParseErr.Fail(c, l) then
                    ret (c * 100) + l
                end

                ret (byName, byDeclaredOrder)
            end
            """;

        var result = VerdandiInterpreter.CompileAndRun(source);
        Assert.True(result.Succeeded, result.ToCanonicalOutcome());
        var tup = Assert.IsType<TupleValue>(result.Value);
        Assert.Equal(42210, Assert.IsType<IntValue>(tup.Elements[0]).Value);
        Assert.Equal(42210, Assert.IsType<IntValue>(tup.Elements[1]).Value);
    }

    [Fact]
    public void Bug3_ArraySet_RejectsImmutableArrayAndImmutableBorrow()
    {
        const string immutableSliceSource = """
            func Main yields None
                let arr = Array(length = 3, fill = 1)
                let slice = arr.slice(start = 0, length = 2)
                slice.set(index = 0, value = 99)
                ret
            end
            """;

        var rSlice = VerdandiInterpreter.CompileAndRun(immutableSliceSource);
        Assert.False(rSlice.Succeeded);
        Assert.Contains("immutable", rSlice.RuntimeError, StringComparison.OrdinalIgnoreCase);

        const string immutableBorrowSource = """
            func Main yields None
                let arr = Array(length = 3, fill = 1)
                borrow arr as r do
                    r.set(index = 0, value = 99)
                end
                ret
            end
            """;

        var rBorrow = VerdandiInterpreter.CompileAndRun(immutableBorrowSource);
        Assert.False(rBorrow.Succeeded);
        Assert.Contains("immutable", rBorrow.RuntimeError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Bug4_ResolveBorrowRef_RejectsMutableReborrowThroughImmutableBorrowAndForwardsMutableReborrow()
    {
        const string reborrowEntrySource = """
            struct Pair
            has
                left : i32 = 1
                right : i32 = 2
            end

            func MutReborrow
                p : mut Pair
            yields i32
                borrow! p as bad do
                    bad.left = 99
                end
                ret p.left
            end

            func MutFieldReborrow
                p : mut Pair
            yields i32
                borrow! p.left as bad do
                    let _ = bad
                end
                ret p.left
            end

            func ValidNestedMutReborrow yields i32
                let p = mut Pair with left = 1, right = 2 end
                borrow! p as r1 do
                    borrow! r1 as r2 do
                        r2.left = 77
                    end
                end
                ret p.left
            end
            """;

        var program = VerdandiInterpreter.CompileAndLower(reborrowEntrySource);
        var backing = new StructValue(
            "main.Pair",
            isMutable: true,
            isLinear: false,
            new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
            {
                ["left"] = new IntValue(1, PrimitiveType.I32),
                ["right"] = new IntValue(2, PrimitiveType.I32),
            },
            new HashSet<string>(StringComparer.Ordinal));
        var immBorrow = new BorrowRefValue(() => backing, null, isMutable: false, "p");

        var rBad = VerdandiInterpreter.Run(program, "MutReborrow", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["p"] = immBorrow,
        });
        Assert.False(rBad.Succeeded);
        Assert.Contains("immutable borrow", rBad.RuntimeError, StringComparison.OrdinalIgnoreCase);

        var rBadField = VerdandiInterpreter.Run(program, "MutFieldReborrow", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["p"] = immBorrow,
        });
        Assert.False(rBadField.Succeeded);
        Assert.Contains("immutable borrow", rBadField.RuntimeError, StringComparison.OrdinalIgnoreCase);

        var rGood = VerdandiInterpreter.Run(program, "ValidNestedMutReborrow");
        Assert.True(rGood.Succeeded, rGood.ToCanonicalOutcome());
        Assert.Equal(77, Assert.IsType<IntValue>(rGood.Value).Value);
    }

    [Fact]
    public void Bug5_ForLoopRange_PreservesExactSignedAndUnsignedIntegerElementTypes()
    {
        const string source = """
            func LastI64
                start : i64
                stop : i64
            yields Any
                let out = Array(length = 4, fill = start)
                var idx = 0
                for x in start..stop do
                    out.set(index = idx, value = x)
                    idx = idx + 1
                end
                ret out.get(index = 3)
            end

            func LastU8Inclusive
                start : u8
                stop : u8
            yields Any
                let out = Array(length = 5, fill = start)
                var idx = 0
                for x in start..=stop do
                    out.set(index = idx, value = x)
                    idx = idx + 1
                end
                ret out.get(index = 4)
            end
            """;

        var program = VerdandiInterpreter.CompileAndLower(source);

        var rI64 = VerdandiInterpreter.Run(program, "LastI64", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["start"] = new IntValue(1_000_000_000_000L, PrimitiveType.I64),
            ["stop"] = new IntValue(1_000_000_000_004L, PrimitiveType.I64),
        });
        Assert.True(rI64.Succeeded, rI64.ToCanonicalOutcome());
        var i64Val = Assert.IsType<IntValue>(rI64.Value);
        Assert.Equal(PrimitiveType.I64, i64Val.IntType);
        Assert.Equal(1_000_000_000_003L, i64Val.Value);

        var rU8 = VerdandiInterpreter.Run(program, "LastU8Inclusive", new Dictionary<string, VerdandiValue>(StringComparer.Ordinal)
        {
            ["start"] = new UIntValue(1, PrimitiveType.U8),
            ["stop"] = new UIntValue(5, PrimitiveType.U8),
        });
        Assert.True(rU8.Succeeded, rU8.ToCanonicalOutcome());
        var u8Val = Assert.IsType<UIntValue>(rU8.Value);
        Assert.Equal(PrimitiveType.U8, u8Val.IntType);
        Assert.Equal(5UL, u8Val.Value);

        // Unsigned range value canonical string & equality
        var ur1 = RangeValue.FromUnsigned(1, 5, isInclusive: true, PrimitiveType.U8);
        var ur2 = RangeValue.FromUnsigned(1, 5, isInclusive: true, PrimitiveType.U8);
        Assert.True(ur1.ValueEquals(ur2));
        Assert.Equal("1..=5", ur1.ToCanonicalString());
    }
}
