using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Frontend;
using Verdandi.Interpreter;
using Verdandi.Interpreter.Ir;
using Xunit;

namespace Verdandi.Stdlib.Tests;

public sealed class SystemsLanguageExtensionsTests
{
    private static VerdandiValue RunInterpreterAndValidateCompiler(string source, string entry = "Main")
    {
        var frontend = FrontendPipeline.Compile(source);
        Assert.False(frontend.HasErrors, string.Join("; ", frontend.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var ir = IrLowerer.Lower(frontend);
        var eval = Verdandi.Interpreter.Eval.VerdandiEvaluator.Evaluate(ir, entry);
        Assert.True(eval.Succeeded, eval.RuntimeError ?? eval.UnhandledEffect?.ToCanonicalString() ?? "Unknown failure");

        var compiled = VerdandiCompiler.Compile(source);
        Assert.False(compiled.HasErrors, string.Join("; ", compiled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(compiled.Container);
        var val = IsaValidator.Validate(compiled.Container!, new ValidationOptions(VerifyContentHashes: true));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var decoded = LbcCodec.Decode(compiled.LbcBytes.Span);
        Assert.True(decoded.IsSuccess);

        return eval.Value!;
    }

    [Fact]
    public void Typed_Numeric_Literal_Suffixes_And_Contextual_Inference_Work_EndToEnd()
    {
        const string source = """
            func AddU64
                a : u64
                b : u64
            yields u64
                ret a + b
            end

            func Main yields u64
                let a : u8 = 0xFFu8
                let b : u16 = 0o77u16
                let c : u32 = 0b1010_0101u32
                let d : u64 = 42
                let e : i8 = -128i8
                let f : i16 = -32768i16
                let g : i32 = -2147483648i32
                let h : i64 = 100i64
                let flt : f32 = 1.5f32
                let dbl : f64 = 2.25
                let sum = AddU64(a = d, b = 8)
                let check_neg = ((e == -128i8) and (f == -32768i16)) and (g == -2147483648i32)
                if check_neg and ((flt.ToF64() + dbl) > 3.5) then
                    ret ((sum + a.ToU64()) + b.ToU64()) + (c.ToU64() + h.ToU64())
                end
                ret 0u64
            end
            """;

        var value = RunInterpreterAndValidateCompiler(source);
        var u64 = Assert.IsType<UIntValue>(value);
        // 50 + 255 + 63 + 165 + 100 = 633
        Assert.Equal(633UL, u64.Value);
    }

    [Fact]
    public void Full_64Bit_Unsigned_Literal_Compiles_And_Interprets_Cleanly()
    {
        const string source = """
            func Main yields u64
                let max_u64 = 0xFFFF_FFFF_FFFF_FFFFu64
                ret max_u64.BitXor(other = 0xFFFF_FFFF_FFFF_FF00u64)
            end
            """;

        var value = RunInterpreterAndValidateCompiler(source);
        var u64 = Assert.IsType<UIntValue>(value);
        Assert.Equal(0xFFUL, u64.Value);
    }

    [Fact]
    public void All_Bitwise_Intrinsics_Work_With_Named_And_Punning_Args_And_Emit_Single_OpBit_Nodes()
    {
        const string source = """
            func Main yields u32
                let x = 0x1234_5678u32
                let mask = 0x00FF_00FFu32
                let bits = 8u32
                let a = x.BitAnd(mask)
                let b = a.BitOr(other = 0x0000_0001u32)
                let c = b.BitXor(other = 0x0000_0001u32)
                let d = c.Shl(bits)
                let e = d.Shr(bits = 8u32)
                let r1 = x.Rotl(bits = 4u32).Rotr(bits = 4u32)
                let bs = 0x1234_5678u32.Bswap()
                let pop = 0x0F0F_0000u32.Popcnt()
                let clz = 0x0000_0001u32.Clz()
                let ctz = 0x0000_0010u32.Ctz()
                let inv = 0xFFFF_FFFEu32.BitNot()
                let sar = (-16i32).Sar(bits = 2u32)
                if ((r1 == x) and (bs == 0x7856_3412u32)) and ((sar == -4i32) and (e == 0x0034_0078u32)) then
                    ret ((pop + clz) + ctz) + inv
                end
                ret 0u32
            end
            """;

        var value = RunInterpreterAndValidateCompiler(source);
        var u32 = Assert.IsType<UIntValue>(value);
        // pop(8) + clz(31) + ctz(4) + inv(1) = 44
        Assert.Equal(44u, u32.Value);

        var compiled = VerdandiCompiler.Compile(source);
        var bitOps = compiled.Container!.Templates
            .SelectMany(static t => t.Nodes)
            .Where(static n => n.Kind == NodeKind.OpBit)
            .Select(static n => (BitOp)n.SubOpOrLabel)
            .ToHashSet();

        Assert.Contains(BitOp.And, bitOps);
        Assert.Contains(BitOp.Or, bitOps);
        Assert.Contains(BitOp.Xor, bitOps);
        Assert.Contains(BitOp.Shl, bitOps);
        Assert.Contains(BitOp.Shr, bitOps);
        Assert.Contains(BitOp.Sar, bitOps);
        Assert.Contains(BitOp.Rotl, bitOps);
        Assert.Contains(BitOp.Rotr, bitOps);
        Assert.Contains(BitOp.Bswap, bitOps);
        Assert.Contains(BitOp.Popcnt, bitOps);
        Assert.Contains(BitOp.Clz, bitOps);
        Assert.Contains(BitOp.Ctz, bitOps);
        Assert.Contains(BitOp.Not, bitOps);
    }

    [Fact]
    public void Wrapping_Saturating_Vs_Checked_Overflow_And_Float_Helpers_Work()
    {
        const string source = """
            func Main yields i32
                let w_add = 250u8.AddWrap(other = 10u8)
                let w_sub = 2u8.SubWrap(other = 5u8)
                let w_mul = 20u8.MulWrap(other = 20u8)
                let s_add = 250u8.AddSat(other = 20u8)
                let s_sub = 5u8.SubSat(other = 20u8)
                let s_mul = 20u8.MulSat(other = 20u8)
                let i_sat = 100i8.AddSat(other = 100i8)

                let f = (-9.0).Abs().Sqrt()
                let fl = 2.9.Floor()
                let ce = 2.1.Ceil()
                let mn = 4.0.Min(other = 2.0)
                let mx = 4.0.Max(other = 7.0)
                let f_sum = (((f + fl) + ce) + mn) + mx

                let ok_wrap = ((w_add == 4u8) and (w_sub == 253u8)) and ((w_mul == 144u8) and (s_add == 255u8))
                let ok_sat = ((s_sub == 0u8) and (s_mul == 255u8)) and (i_sat == 127i8)
                if ok_wrap and ok_sat then
                    ret f_sum.ToI32()
                end
                ret -1
            end
            """;

        var value = RunInterpreterAndValidateCompiler(source);
        var i32 = Assert.IsType<IntValue>(value);
        // 3 + 2 + 3 + 2 + 7 = 17
        Assert.Equal(17, i32.Value);

        // Negative control: default checked `+` on u8 overflows and aborts with Overflow effect!
        const string overflowSrc = """
            func Main yields u8
                let x = 250u8
                ret x + 10u8
            end
            """;
        var overflowRes = VerdandiInterpreter.CompileAndRun(overflowSrc);
        Assert.False(overflowRes.Succeeded);
        Assert.NotNull(overflowRes.UnhandledEffect);
        Assert.Equal("Overflow", overflowRes.UnhandledEffect!.EffectName);
    }

    [Fact]
    public void Arrays_Repeat_Literals_Indexing_Nested_Mutation_And_String_Bytes_Work()
    {
        const string source = """
            struct Inner
            has
                val : i32
                buf : Array[4, u8]
            end

            struct Outer
            has
                inner : Inner
            end

            func Main yields i32
                let lit = [10u8, 20u8, 30u8, 40u8]
                var rep = mut [0u8; 8]
                rep[0] = lit[1]
                rep[7] = lit[3]

                let out_obj = mut Outer with
                    inner = mut Inner with
                        val = 5
                        buf = mut [1u8, 2u8, 3u8, 4u8]
                    end
                end
                out_obj.inner.val = out_obj.inner.val + 10
                out_obj.inner.buf[2] = 99u8

                let s = "Hello"
                let t = s.Concat(other = "!")
                let sub = t.Slice(start = 1, length = 4)
                let blen = t.ByteLen()
                let b0 = sub.ByteAt(index = 0)

                // 20 + 40 + 15 + 99 + 6 + 101('e') = 281
                ret ((((rep[0].ToI32() + rep[7].ToI32()) + out_obj.inner.val) + out_obj.inner.buf[2].ToI32()) + blen) + b0.ToI32()
            end
            """;

        var value = RunInterpreterAndValidateCompiler(source);
        var i32 = Assert.IsType<IntValue>(value);
        Assert.Equal(281, i32.Value);

        // Negative control: out-of-bounds array indexing aborts with ContractViolation.
        const string oobSrc = """
            func Main yields u8
                let a = [1u8, 2u8, 3u8]
                ret a[5]
            end
            """;
        var oob = VerdandiInterpreter.CompileAndRun(oobSrc);
        Assert.False(oob.Succeeded);
        Assert.NotNull(oob.UnhandledEffect);
        Assert.Equal("ContractViolation", oob.UnhandledEffect!.EffectName);
    }

    [Fact]
    public void CompileTime_Monomorphization_Specializes_Generic_Funcs_Structs_And_Multi_Impl_Interfaces()
    {
        const string source = """
            interface IScore
            has
                func Value yields i32 end
            end

            struct Alpha
            has
                x : i32
            implements IScore
                func Value yields i32
                    ret x * 2
                end
            end

            struct Beta
            has
                y : i32
            implements IScore
                func Value yields i32
                    ret y + 10
                end
            end

            struct Box
            where
                t : Free
            has
                item : t

                func Get yields t
                    ret item
                end
            end

            func PickHigher
                a : t
                b : t
            where
                t : Free
                t <: IScore
            yields i32
                let va = a.Value()
                let vb = b.Value()
                if va >= vb then
                    ret va
                else
                    ret vb
                end
            end

            func Main yields i32
                let a1 = Alpha with x = 3 end
                let a2 = Alpha with x = 7 end
                let b1 = Beta with y = 5 end
                let b2 = Beta with y = 12 end
                let hi_a = PickHigher(a = a1, b = a2)
                let hi_b = PickHigher(a = b1, b = b2)
                let bx = Box[i32] with item = 4 end
                let by = Box[u64] with item = 6u64 end
                ret ((hi_a + hi_b) + bx.Get()) + by.Get().ToI32()
            end
            """;

        var value = RunInterpreterAndValidateCompiler(source);
        var i32 = Assert.IsType<IntValue>(value);
        // 14 + 22 + 4 + 6 = 46
        Assert.Equal(46, i32.Value);

        var compiled = VerdandiCompiler.Compile(source);
        var tplNames = compiled.Container!.Templates.Select(static t => t.Name).ToHashSet(StringComparer.Ordinal);
        // Verify distinct monomorphized templates were specialized for Alpha & Beta and Box[i32] & Box[u64]!
        Assert.Contains(tplNames, static n => n.Contains("PickHigher__mono", StringComparison.Ordinal) && n.Contains("Alpha", StringComparison.Ordinal));
        Assert.Contains(tplNames, static n => n.Contains("PickHigher__mono", StringComparison.Ordinal) && n.Contains("Beta", StringComparison.Ordinal));
        Assert.Contains(tplNames, static n => n.Contains("Box__Get__mono__i32", StringComparison.Ordinal));
        Assert.Contains(tplNames, static n => n.Contains("Box__Get__mono__u64", StringComparison.Ordinal));
    }

    [Fact]
    public void Extern_Lasm_Is_Rejected_In_Ordinary_Modules_And_Allowed_When_Explicitly_Enabled()
    {
        const string source = """
            extern lasm func RawSend(cap : u64, cmd : u64) yields u64 = "@tcb_io_send"

            func Main yields u64
                ret RawSend(cap = 1u64, cmd = 0x0100u64)
            end
            """;

        // 1. Default unprivileged compilation MUST reject with VRD4020.
        var denied = VerdandiCompiler.Compile(source);
        Assert.True(denied.HasErrors);
        Assert.Contains(denied.Diagnostics, static d => d.Code == "VRD4020");

        // 2. Privileged compilation (AllowExternLasm = true) succeeds and emits ExternalImport.
        var allowed = VerdandiCompiler.Compile(source, new CompilerOptions(AllowExternLasm: true));
        Assert.False(allowed.HasErrors, string.Join("; ", allowed.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(allowed.Container);
        Assert.Contains(allowed.Container!.Imports, static i => i.Alias == "@tcb_io_send");
        Assert.True(IsaValidator.Validate(allowed.Container!, new ValidationOptions(VerifyContentHashes: true)).IsSuccess);

        // 3. Linking against the TCB stub container resolves `@tcb_io_send` cleanly to a self-contained `.lbc`!
        var tcbStub = VerdandiStdlibCatalog.BuildTcbIntrinsicStubContainer();
        var linked = LbcLinker.LinkSingleContainer(
            [
                new LbcModuleInput("tcb", tcbStub, Kind: LbcBundleKind.TcbLasm),
                new LbcModuleInput("caller", allowed.Container!, allowed.ContainerHash, Kind: LbcBundleKind.VerdandiService),
            ],
            options: new LbcLinkOptions(EntryModuleName: "caller"));
        Assert.False(linked.HasErrors, string.Join("; ", linked.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.Empty(linked.Container!.Imports);
        Assert.True(IsaValidator.Validate(linked.Container!, new ValidationOptions(VerifyContentHashes: true)).IsSuccess);
    }

    [Fact]
    public void Long_MinValue_Literal_And_Utf8_String_Length_Work_Cleanly()
    {
        const string source = """
            func Main yields i64
                let min_i64 : i64 = -9223372036854775808i64
                let utf8_str = "Hérmjöll"
                let l1 = utf8_str.len()
                let l2 = utf8_str.ByteLen()
                if (min_i64 < 0i64) and ((l1 == l2) and (l1 == 10)) then
                    ret min_i64
                end
                ret 0i64
            end
            """;

        var value = RunInterpreterAndValidateCompiler(source);
        var i64 = Assert.IsType<IntValue>(value);
        Assert.Equal(long.MinValue, i64.Value);

        // Positive 9223372036854775808i64 without unary minus MUST be rejected by TypeChecker (VRD3012).
        const string badPos = """
            func Main yields i64
                ret 9223372036854775808i64
            end
            """;
        var fe = FrontendPipeline.Compile(badPos);
        Assert.True(fe.HasErrors);
        Assert.Contains(fe.Diagnostics, static d => d.Code == "VRD3012");
    }

    [Fact]
    public void Float_To_Int_Conversions_Saturate_Deterministically_On_NaN_Inf_And_Oob()
    {
        const string source = """
            func Main yields bool
                let zero = 0.0
                let nan = zero / zero
                let pinf = 1.0 / zero
                let ninf = -1.0 / zero
                let ok_nan = ((nan.ToI32() == 0) and (nan.ToI64() == 0i64)) and ((nan.ToU8() == 0u8) and (nan.ToU64() == 0u64))
                let ok_inf = ((pinf.ToI8() == 127i8) and (ninf.ToI8() == -128i8)) and ((pinf.ToU8() == 255u8) and (ninf.ToU8() == 0u8))
                let ok_oob = ((1000.0.ToI8() == 127i8) and ((-1000.0).ToU16() == 0u16)) and (pinf.ToI64() == 9223372036854775807i64)
                ret (ok_nan and ok_inf) and ok_oob
            end
            """;

        var value = RunInterpreterAndValidateCompiler(source);
        Assert.True(Assert.IsType<BoolValue>(value).Value);
    }

    [Fact]
    public void Existential_Interface_Coercion_And_Dispatch_And_ZeroDup_Lens_Mutation_Work()
    {
        const string source = """
            interface IScore
            has
                func Value yields i32 end
            end

            struct Alpha
            has
                x : i32
            implements IScore
                func Value yields i32
                    ret x * 2
                end
            end

            struct Beta
            has
                y : i32
            implements IScore
                func Value yields i32
                    ret y + 10
                end
            end

            func EvalAny
                s : IScore
            yields i32
                ret s.Value()
            end

            struct DeepInner
            has
                n : i32
            end

            struct DeepMid
            has
                inner : DeepInner
            end

            struct DeepOuter
            has
                mid : DeepMid
            end

            func MutateDeep yields i32
                let o = mut DeepOuter with
                    mid = mut DeepMid with
                        inner = mut DeepInner with n = 5 end
                    end
                end
                o.mid.inner.n = 42
                ret o.mid.inner.n
            end

            func Main yields i32
                let a = Alpha with x = 6 end
                let b = Beta with y = 7 end
                ret (EvalAny(s = a) + EvalAny(s = b)) + MutateDeep()
            end
            """;

        var value = RunInterpreterAndValidateCompiler(source);
        // 12 + 17 + 42 = 71
        Assert.Equal(71, Assert.IsType<IntValue>(value).Value);

        // Verify linear lens mutation in `MutateDeep` emits ZERO DUP nodes (no duplication of `o` or `o.mid`)!
        var compiled = VerdandiCompiler.Compile(source);
        var mutateTpl = compiled.Container!.Templates.Single(static t => t.Name == "MutateDeep");
        Assert.DoesNotContain(mutateTpl.Nodes, static n => n.Kind == NodeKind.Comb && n.SubOpOrLabel > 0);
    }

    [Fact]
    public void Linearity_Checker_Rejects_Linear_Array_Repeat_Index_Copy_Overwrite_And_Borrow_Escape()
    {
        // 1. ArrayRepeatExpr with linear struct -> VRD4021
        const string repeatLinear = """
            linear struct Tok
            has
                id : u64
                consume func Drop yields u64 ret id end
            end
            func Main yields i32
                let t = Tok with id = 1u64 end
                let arr = [t; 4]
                ret 0
            end
            """;
        var r1 = FrontendPipeline.Compile(repeatLinear);
        Assert.True(r1.HasErrors);
        Assert.Contains(r1.Diagnostics, static d => d.Code == "VRD4021");

        // 2. Reading owned linear element from arr[0] -> VRD4022
        const string readLinearElem = """
            linear struct Tok
            has
                id : u64
                consume func Drop yields u64 ret id end
            end
            func Main yields u64
                let a = [Tok with id = 1u64 end]
                let x = a[0]
                ret x.Drop()
            end
            """;
        var r2 = FrontendPipeline.Compile(readLinearElem);
        Assert.True(r2.HasErrors);
        Assert.Contains(r2.Diagnostics, static d => d.Code == "VRD4022");

        // 3. Overwriting linear element in arr[0] = v -> VRD4022
        const string overwriteLinearElem = """
            linear struct Tok
            has
                id : u64
                consume func Drop yields u64 ret id end
            end
            func Main yields i32
                var a = mut [Tok with id = 1u64 end]
                a[0] = Tok with id = 2u64 end
                ret 0
            end
            """;
        var r3 = FrontendPipeline.Compile(overwriteLinearElem);
        Assert.True(r3.HasErrors);
        Assert.Contains(r3.Diagnostics, static d => d.Code == "VRD4022");

        // 4. Lexical borrow escaping into array literal & array repeat -> VRD4008
        const string borrowIntoArr = """
            func Main yields i32
                let x : i32 = 10
                let arr = [borrow x]
                ret arr.len()
            end
            """;
        var r4 = FrontendPipeline.Compile(borrowIntoArr);
        Assert.True(r4.HasErrors);
        Assert.Contains(r4.Diagnostics, static d => d.Code == "VRD4008");

        const string borrowIntoRepeat = """
            func Main yields i32
                let x : i32 = 10
                let arr = [borrow x; 2]
                ret arr.len()
            end
            """;
        var r5 = FrontendPipeline.Compile(borrowIntoRepeat);
        Assert.True(r5.HasErrors);
        Assert.Contains(r5.Diagnostics, static d => d.Code == "VRD4008");
    }

    [Fact]
    public void Unprivileged_Modules_Cannot_Call_Imported_ExternLasm_Or_Forge_StdIo_Caps()
    {
        // 1. Direct call to a public `extern lasm` function imported from a privileged module MUST fail with VRD4020.
        const string privMod = """
            extern lasm func RawSysCall(x : u64) yields u64 = "@tcb_io_send"
            """;
        const string unprivCaller = """
            import priv
            func Main yields u64
                ret priv.RawSysCall(x = 1u64)
            end
            """;
        var proj1 = VerdandiCompiler.CompileProject([
            new VerdandiSourceModule("priv", privMod, "priv.vrd", AllowExternLasm: true),
            new VerdandiSourceModule("user", unprivCaller, "user.vrd", AllowExternLasm: false),
        ]);
        Assert.True(proj1.HasErrors);
        Assert.Contains(proj1.Diagnostics, static d => d.Code == "VRD4020");

        // 2. Unprivileged user attempting to call `std/io._TcbIoSend` or forge `std/io.DeviceCap` MUST be rejected!
        const string forgeCap = """
            import std/io as io
            func Main yields u64
                let forged = io._WrapDeviceCap(raw_handle = 999u64, device_kind = 0x0006u16)
                ret forged.Release()
            end
            """;
        var proj2 = VerdandiStdlibCatalog.CompileWithStdlib(forgeCap, includeIo: true);
        Assert.True(proj2.HasErrors);

        const string directTcb = """
            import std/io as io
            func Main yields u64
                ret io._TcbIoSend(cap_handle = 1u64, command = 0u64, argument = 0u64, payload_buf = 0u64)
            end
            """;
        var proj3 = VerdandiStdlibCatalog.CompileWithStdlib(directTcb, includeIo: true);
        Assert.True(proj3.HasErrors);
    }

    [Fact]
    public void Monomorphized_Generic_Struct_Methods_Do_Not_Collide_Across_Namespaces()
    {
        const string nsA = """
            struct Wrap
            where
                t : Free
            has
                val : t
                func Get yields t ret val end
            end
            func MakeA yields i32
                let w = Wrap[i32] with val = 10 end
                ret w.Get()
            end
            """;
        const string nsB = """
            struct Wrap
            where
                t : Free
            has
                val : t
                func Get yields t ret val end
            end
            func MakeB yields i32
                let w = Wrap[i32] with val = 20 end
                ret w.Get()
            end
            """;
        const string entry = """
            import a
            import b
            func Main yields i32
                ret a.MakeA() + b.MakeB()
            end
            """;
        var proj = VerdandiCompiler.CompileProject(
            [
                new VerdandiSourceModule("a", nsA, "a.vrd"),
                new VerdandiSourceModule("b", nsB, "b.vrd"),
                new VerdandiSourceModule("main", entry, "main.vrd"),
            ],
            entryNamespace: "main",
            linkSingleContainer: true);
        Assert.False(proj.HasErrors, string.Join("; ", proj.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(proj.LinkedResult?.Container);
        Assert.True(IsaValidator.Validate(proj.LinkedResult!.Container!, new ValidationOptions(VerifyContentHashes: true)).IsSuccess);
    }
}
