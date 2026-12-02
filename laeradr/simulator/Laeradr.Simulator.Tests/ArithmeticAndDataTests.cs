using System.Collections.Immutable;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Simulator.Tests;

public sealed class ArithmeticAndDataTests
{
    private static SimValue RunBinaryOp(NodeDescriptor op, NodeDescriptor a, NodeDescriptor b)
    {
        var tpl = new NetTemplate(
            "binop",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [a, op, b],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var res = ChipSimulator.RunContainer(
            TileRulesTests.MakeContainer([tpl]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(res.ReachedNormalForm);
        return res.NormalForm;
    }

    [Theory]
    [InlineData(IntOp.AddChecked, 10, 32, 42)]
    [InlineData(IntOp.SubChecked, 50, 8, 42)]
    [InlineData(IntOp.MulChecked, 6, 7, 42)]
    [InlineData(IntOp.DivChecked, 84, 2, 42)]
    [InlineData(IntOp.RemChecked, 47, 5, 2)]
    [InlineData(IntOp.AddWrap, int.MaxValue, 1, int.MinValue)]
    [InlineData(IntOp.SubWrap, int.MinValue, 1, int.MaxValue)]
    [InlineData(IntOp.MulWrap, 0x10000, 0x10000, 0)]
    [InlineData(IntOp.AddSat, int.MaxValue, 100, int.MaxValue)]
    [InlineData(IntOp.SubSat, int.MinValue, 100, int.MinValue)]
    [InlineData(IntOp.MulSat, int.MaxValue, 2, int.MaxValue)]
    public void OpInt_Signed32_AllVariants(IntOp op, int a, int b, int expected)
    {
        var val = RunBinaryOp(NodeDescriptor.OpInt(op), NodeDescriptor.ImmI32(a), NodeDescriptor.ImmI32(b));
        Assert.Equal(SimValueKind.I32, val.Kind);
        Assert.Equal(expected, val.AsI32());
    }

    [Theory]
    [InlineData(IntOp.AddChecked, int.MaxValue, 1, ErrCodes.Overflow)]
    [InlineData(IntOp.SubChecked, int.MinValue, 1, ErrCodes.Overflow)]
    [InlineData(IntOp.MulChecked, int.MaxValue, 2, ErrCodes.Overflow)]
    [InlineData(IntOp.DivChecked, 10, 0, ErrCodes.DivByZero)]
    [InlineData(IntOp.RemChecked, 10, 0, ErrCodes.DivByZero)]
    [InlineData(IntOp.DivChecked, int.MinValue, -1, ErrCodes.Overflow)]
    [InlineData(IntOp.RemChecked, int.MinValue, -1, ErrCodes.Overflow)]
    public void OpInt_Signed32_Errors(IntOp op, int a, int b, ushort expectedErr)
    {
        var val = RunBinaryOp(NodeDescriptor.OpInt(op), NodeDescriptor.ImmI32(a), NodeDescriptor.ImmI32(b));
        Assert.Equal(SimValueKind.Err, val.Kind);
        Assert.Equal(expectedErr, val.AsErrorCode());
    }

    [Theory]
    [InlineData(IntOp.UAddChecked, 10u, 32u, 42u)]
    [InlineData(IntOp.USubChecked, 50u, 8u, 42u)]
    [InlineData(IntOp.UMulChecked, 6u, 7u, 42u)]
    [InlineData(IntOp.UDivChecked, 84u, 2u, 42u)]
    [InlineData(IntOp.URemChecked, 47u, 5u, 2u)]
    [InlineData(IntOp.UAddSat, uint.MaxValue, 10u, uint.MaxValue)]
    [InlineData(IntOp.USubSat, 5u, 10u, 0u)]
    [InlineData(IntOp.UMulSat, uint.MaxValue, 2u, uint.MaxValue)]
    public void OpInt_Unsigned32_AllVariants(IntOp op, uint a, uint b, uint expected)
    {
        var val = RunBinaryOp(NodeDescriptor.OpInt(op), NodeDescriptor.ImmU32(a), NodeDescriptor.ImmU32(b));
        Assert.Equal(SimValueKind.U32, val.Kind);
        Assert.Equal(expected, val.AsU32());
    }

    [Fact]
    public void OpInt_Num64_SignedAndUnsigned_CheckedAndSaturating()
    {
        var sum = RunBinaryOp(NodeDescriptor.OpInt(IntOp.AddChecked), NodeDescriptor.Num64I64(1_000_000_000_000L), NodeDescriptor.Num64I64(2_000_000_000_000L));
        Assert.Equal(SimValueKind.I64, sum.Kind);
        Assert.Equal(3_000_000_000_000L, sum.AsI64());

        var ovf = RunBinaryOp(NodeDescriptor.OpInt(IntOp.AddChecked), NodeDescriptor.Num64I64(long.MaxValue), NodeDescriptor.Num64I64(1));
        Assert.Equal(SimValueKind.Err, ovf.Kind);
        Assert.Equal(ErrCodes.Overflow, ovf.AsErrorCode());

        var uSat = RunBinaryOp(NodeDescriptor.OpInt(IntOp.UAddSat), NodeDescriptor.Num64U64(ulong.MaxValue), NodeDescriptor.Num64U64(5));
        Assert.Equal(SimValueKind.U64, uSat.Kind);
        Assert.Equal(ulong.MaxValue, uSat.AsU64());

        var uDiv0 = RunBinaryOp(NodeDescriptor.OpInt(IntOp.UDivChecked), NodeDescriptor.Num64U64(10), NodeDescriptor.Num64U64(0));
        Assert.Equal(SimValueKind.Err, uDiv0.Kind);
        Assert.Equal(ErrCodes.DivByZero, uDiv0.AsErrorCode());
    }

    [Theory]
    [InlineData(BitOp.And, 0b1100u, 0b1010u, 0b1000u)]
    [InlineData(BitOp.Or, 0b1100u, 0b1010u, 0b1110u)]
    [InlineData(BitOp.Xor, 0b1100u, 0b1010u, 0b0110u)]
    [InlineData(BitOp.Shl, 1u, 4u, 16u)]
    [InlineData(BitOp.Shr, 16u, 2u, 4u)]
    [InlineData(BitOp.Sar, 0x8000_0000u, 1u, 0xC000_0000u)]
    [InlineData(BitOp.Clz, 0x0001_0000u, 0u, 15u)]
    [InlineData(BitOp.Popcnt, 0b1011_0101u, 0u, 5u)]
    public void OpBit_AllVariants(BitOp op, uint a, uint b, uint expected)
    {
        var val = RunBinaryOp(NodeDescriptor.OpBit(op), NodeDescriptor.ImmU32(a), NodeDescriptor.ImmU32(b));
        Assert.Equal(SimValueKind.U32, val.Kind);
        Assert.Equal(expected, val.AsU32());
    }

    [Theory]
    [InlineData(CmpOp.Eq, 5, 5, true)]
    [InlineData(CmpOp.Ne, 5, 6, true)]
    [InlineData(CmpOp.LtSigned, -3, 2, true)]
    [InlineData(CmpOp.LeSigned, 2, 2, true)]
    [InlineData(CmpOp.GtSigned, 5, -1, true)]
    [InlineData(CmpOp.GeSigned, 5, 5, true)]
    public void OpCmp_SignedVariants(CmpOp op, int a, int b, bool expected)
    {
        var val = RunBinaryOp(NodeDescriptor.OpCmp(op), NodeDescriptor.ImmI32(a), NodeDescriptor.ImmI32(b));
        Assert.Equal(SimValueKind.Bool, val.Kind);
        Assert.Equal(expected, val.AsBool());
    }

    [Fact]
    public void OpCmp_UnsignedAndFloatVariants()
    {
        Assert.True(RunBinaryOp(NodeDescriptor.OpCmp(CmpOp.GtUnsigned), NodeDescriptor.ImmU32(uint.MaxValue), NodeDescriptor.ImmU32(1)).AsBool());
        Assert.True(RunBinaryOp(NodeDescriptor.OpCmp(CmpOp.LtFloat), NodeDescriptor.Num64F64(1.5), NodeDescriptor.Num64F64(2.5)).AsBool());
        Assert.True(RunBinaryOp(NodeDescriptor.OpCmp(CmpOp.EqFloat), NodeDescriptor.ImmF32(3.25f), NodeDescriptor.ImmF32(3.25f)).AsBool());
    }

    [Fact]
    public void OpFlt_BinaryAndUnaryVariants()
    {
        Assert.Equal(5.5, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Add), NodeDescriptor.Num64F64(2.0), NodeDescriptor.Num64F64(3.5)).AsF64());
        Assert.Equal(1.5, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Sub), NodeDescriptor.Num64F64(5.0), NodeDescriptor.Num64F64(3.5)).AsF64());
        Assert.Equal(7.0, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Mul), NodeDescriptor.Num64F64(2.0), NodeDescriptor.Num64F64(3.5)).AsF64());
        Assert.Equal(2.5, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Div), NodeDescriptor.Num64F64(5.0), NodeDescriptor.Num64F64(2.0)).AsF64());
        Assert.Equal(3.0, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Sqrt), NodeDescriptor.Num64F64(9.0), NodeDescriptor.Era()).AsF64());
        Assert.Equal(42.0, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.FromInt), NodeDescriptor.ImmI32(42), NodeDescriptor.Era()).AsF64());
        Assert.Equal(42L, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToInt), NodeDescriptor.Num64F64(42.9), NodeDescriptor.Era()).AsI64());
        Assert.Equal(3.5f, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.F64ToF32), NodeDescriptor.Num64F64(3.5), NodeDescriptor.Era()).AsF32());
        Assert.Equal(3.5, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.F32ToF64), NodeDescriptor.ImmF32(3.5f), NodeDescriptor.Era()).AsF64());
    }

    [Fact]
    public void Chunk_LoadStoreSliceConcat_WorkInPlaceAndLinearly()
    {
        var raw = new byte[64];
        for (var i = 0; i < 64; i++)
        {
            raw[i] = (byte)(i + 10);
        }

        var chunk = ConstantChunk.Create(raw, "c0");

        // StoreElem at index 5 = 0xAB, then LoadElem at index 5 -> 0xAB.
        var tpl = new NetTemplate(
            "chunk_store_load",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.ChunkConst(0),
                NodeDescriptor.ChunkOperation(ChunkOp.StoreElem),
                NodeDescriptor.ImmU32((5u << 8) | 0xABu),
                NodeDescriptor.ChunkOperation(ChunkOp.LoadElem),
                NodeDescriptor.ImmU32(5u),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Node(3, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux0), PortRef.Node(4, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var res = ChipSimulator.RunContainer(
            TileRulesTests.MakeContainer([tpl], chunks: [chunk]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(res.ReachedNormalForm);
        Assert.Equal(SimValueKind.U8, res.NormalForm.Kind);
        Assert.Equal(0xAB, res.NormalForm.AsU8());

        // Slice(start=2, len=4) then Concat with itself -> 8 bytes.
        var sliceConcatTpl = new NetTemplate(
            "chunk_slice_concat",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.ChunkConst(0),
                NodeDescriptor.ChunkOperation(ChunkOp.Slice),
                NodeDescriptor.ImmU32((2u << 8) | 4u),
                NodeDescriptor.Dup(1),
                NodeDescriptor.ChunkOperation(ChunkOp.Concat),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Node(3, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux0), PortRef.Node(4, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux1), PortRef.Node(4, PortSlot.Aux0)),
                new Wire(PortRef.Node(4, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var scRes = ChipSimulator.RunContainer(
            TileRulesTests.MakeContainer([sliceConcatTpl], chunks: [chunk]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(scRes.ReachedNormalForm);
        Assert.Equal(SimValueKind.Chunk, scRes.NormalForm.Kind);
        Assert.Equal(8UL, scRes.NormalForm.RawScalar);
        Assert.Equal(12, scRes.NormalForm.ChunkBytes[0]);
        Assert.Equal(12, scRes.NormalForm.ChunkBytes[4]);
    }

    [Fact]
    public void ExtMem_LinearStoreThenLoad_PreservesOrderingAndValue()
    {
        // Store 0xDEAD_BEEF at addr 100 -> produces token -> feed token into Load at addr 100 -> CON(value, next_token)
        var tpl = new NetTemplate(
            "ext_mem_roundtrip",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Num64U64(100),
                NodeDescriptor.ExtMem(ExtMemOp.Store),
                NodeDescriptor.Num64U64(0xDEAD_BEEFUL),
                NodeDescriptor.Num64U64(100),
                NodeDescriptor.ExtMem(ExtMemOp.Load),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Principal), PortRef.Node(4, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Node(4, PortSlot.Aux0)),
                new Wire(PortRef.Node(4, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var res = ChipSimulator.RunContainer(
            TileRulesTests.MakeContainer([tpl]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        Assert.True(res.ReachedNormalForm);
        Assert.Equal(SimValueKind.Comb, res.NormalForm.Kind);
        Assert.Equal(0xDEAD_BEEFUL, res.NormalForm.Left!.AsU64());
        Assert.Equal(SimValueKind.Singleton, res.NormalForm.Right!.Kind);
    }
}
