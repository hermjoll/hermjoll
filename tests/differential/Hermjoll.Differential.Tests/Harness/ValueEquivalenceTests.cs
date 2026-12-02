using System.Buffers.Binary;
using System.Text;
using Hermjoll.Differential.Tests.Harness;
using Laeradr.Isa.Model;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Verdandi.Frontend.TypeCheck;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;
using Xunit;

namespace Hermjoll.Differential.Tests.Harness;

public sealed class ValueEquivalenceTests
{
    private static SimulationResult MakeNormalFormSimResult(SimValue value) =>
        new(
            NormalForm: value,
            TotalInteractions: 1,
            PerTileCounters: [],
            PerRegionCounters: [],
            ReplayLog: new ReplayLog([], []),
            FullTrace: [],
            ReachedNormalForm: true,
            StoppedByBreakpoint: false,
            BreakpointHit: null,
            StepBudgetExhausted: false);

    [Fact]
    public void Signed_And_Unsigned_And_Float_Scalars_Compare_Exact()
    {
        Assert.True(ValueEquivalence.CompareValue(new IntValue(-42, PrimitiveType.I8), new SimValue(SimValueKind.I8, unchecked((ulong)(sbyte)-42)), "$").IsEquivalent);
        Assert.True(ValueEquivalence.CompareValue(new IntValue(-1234, PrimitiveType.I16), new SimValue(SimValueKind.I16, unchecked((ulong)(short)-1234)), "$").IsEquivalent);
        Assert.True(ValueEquivalence.CompareValue(new IntValue(-99999, PrimitiveType.I32), new SimValue(SimValueKind.I32, unchecked((ulong)(uint)-99999)), "$").IsEquivalent);
        Assert.True(ValueEquivalence.CompareValue(new IntValue(5_000_000_000L, PrimitiveType.I64), new SimValue(SimValueKind.I64, unchecked((ulong)5_000_000_000L)), "$").IsEquivalent);

        Assert.True(ValueEquivalence.CompareValue(new UIntValue(200, PrimitiveType.U8), new SimValue(SimValueKind.U8, 200), "$").IsEquivalent);
        Assert.True(ValueEquivalence.CompareValue(new UIntValue(60000, PrimitiveType.U16), new SimValue(SimValueKind.U16, 60000), "$").IsEquivalent);
        Assert.True(ValueEquivalence.CompareValue(new UIntValue(3_000_000_000U, PrimitiveType.U32), new SimValue(SimValueKind.U32, 3_000_000_000UL), "$").IsEquivalent);
        Assert.True(ValueEquivalence.CompareValue(new UIntValue(10_000_000_000UL, PrimitiveType.U64), new SimValue(SimValueKind.U64, 10_000_000_000UL), "$").IsEquivalent);

        Assert.True(ValueEquivalence.CompareValue(new FloatValue(1.5f, PrimitiveType.F32), new SimValue(SimValueKind.F32, BitConverter.SingleToUInt32Bits(1.5f)), "$").IsEquivalent);
        Assert.True(ValueEquivalence.CompareValue(new FloatValue(3.25, PrimitiveType.F64), new SimValue(SimValueKind.F64, BitConverter.DoubleToUInt64Bits(3.25)), "$").IsEquivalent);

        // Mismatched width or value must fail cleanly.
        Assert.False(ValueEquivalence.CompareValue(new IntValue(5, PrimitiveType.I64), new SimValue(SimValueKind.I32, 5), "$").IsEquivalent);
        Assert.False(ValueEquivalence.CompareValue(new UIntValue(5, PrimitiveType.U32), new SimValue(SimValueKind.U32, 6), "$").IsEquivalent);
    }

    [Fact]
    public void String_Chunk_And_Abortive_Effect_Codes_Compare_Exact()
    {
        var utf8 = Encoding.UTF8.GetBytes("verdandi");
        var chunk = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(0, 4), utf8.Length);
        utf8.CopyTo(chunk.AsSpan(4));

        var simStr = new SimValue(SimValueKind.Chunk, RawScalar: 64, ChunkBytes: [.. chunk]);
        Assert.True(ValueEquivalence.CompareValue(new StringValue("verdandi"), simStr, "$").IsEquivalent);
        Assert.False(ValueEquivalence.CompareValue(new StringValue("other"), simStr, "$").IsEquivalent);

        var overflowEval = new EvalResult(null, RuntimeEffect.Overflow("add", default), null, 1, null);
        var errOverflow = new SimValue(SimValueKind.Err, LabelOrCode: ErrCodes.Overflow);
        var errDivZero = new SimValue(SimValueKind.Err, LabelOrCode: ErrCodes.DivByZero);

        Assert.True(ValueEquivalence.Compare(overflowEval, MakeNormalFormSimResult(errOverflow), errOverflow).IsEquivalent);
        Assert.False(ValueEquivalence.Compare(overflowEval, MakeNormalFormSimResult(errDivZero), errDivZero).IsEquivalent);
    }
}
