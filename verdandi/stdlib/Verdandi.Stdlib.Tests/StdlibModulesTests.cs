using Laeradr.Isa.Codec;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Storage;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Verdandi.Frontend;
using Verdandi.Interpreter;
using Verdandi.Interpreter.Ir;
using Xunit;

namespace Verdandi.Stdlib.Tests;

public sealed class StdlibModulesTests
{
    private static VerdandiValue EvalWithStdlib(string mainSource, bool includeIo = false)
    {
        var nsSources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [VerdandiStdlibCatalog.BytesNamespace] = VerdandiStdlibCatalog.BytesSource,
            [VerdandiStdlibCatalog.CodecNamespace] = VerdandiStdlibCatalog.CodecSource,
            [VerdandiStdlibCatalog.CollectionsNamespace] = VerdandiStdlibCatalog.CollectionsSource,
            [VerdandiStdlibCatalog.MathNamespace] = VerdandiStdlibCatalog.MathSource,
            ["main"] = mainSource,
        };
        HashSet<string>? allowExtern = null;
        if (includeIo)
        {
            nsSources[VerdandiStdlibCatalog.IoNamespace] = VerdandiStdlibCatalog.IoSource;
            allowExtern = [VerdandiStdlibCatalog.IoNamespace];
        }

        var frontend = FrontendPipeline.CompileMultiNamespace(
            nsSources,
            "main",
            new FrontendOptions("main", ComputeHashes: false),
            allowExtern);
        Assert.False(frontend.HasErrors, string.Join(Environment.NewLine, frontend.Diagnostics.Select(static d => $"{d.Code} ({d.SourcePath}:{d.Span.Line}): {d.Message}")));

        var ir = IrLowerer.Lower(frontend);
        var eval = Verdandi.Interpreter.Eval.VerdandiEvaluator.Evaluate(ir, "Main");
        Assert.True(eval.Succeeded, eval.RuntimeError ?? eval.UnhandledEffect?.ToCanonicalString() ?? "Evaluation failed");
        return eval.Value!;
    }

    [Fact]
    public void All_Five_Stdlib_Modules_Compile_To_Validated_Lbc_And_Link_With_Tcb_Stubs()
    {
        var compiled = VerdandiStdlibCatalog.CompileAllModules();
        Assert.False(compiled.HasErrors, string.Join(Environment.NewLine, compiled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.Equal(5, compiled.Modules.Count);

        foreach (var (nsName, modResult) in compiled.Modules)
        {
            Assert.False(modResult.HasErrors, $"Module {nsName} had errors.");
            Assert.NotNull(modResult.Container);
            var val = IsaValidator.Validate(modResult.Container!, new ValidationOptions(VerifyContentHashes: true));
            Assert.True(val.IsSuccess, $"Module {nsName} failed IsaValidator: {string.Join("; ", val.Diagnostics.Select(static d => d.Message))}");
            Assert.True(LbcCodec.Decode(modResult.LbcBytes.Span).IsSuccess);
        }

        // Link Std.Io + TCB stub container cleanly into a self-contained validated .lbc!
        var tcbStub = VerdandiStdlibCatalog.BuildTcbIntrinsicStubContainer();
        var ioMod = compiled.Modules[VerdandiStdlibCatalog.IoNamespace];
        var linkedIo = LbcLinker.LinkSingleContainer(
            [
                new LbcModuleInput("tcb", tcbStub, Kind: LbcBundleKind.TcbLasm),
                new LbcModuleInput(VerdandiStdlibCatalog.IoNamespace, ioMod.Container!, ioMod.ContainerHash),
            ],
            options: new LbcLinkOptions(EliminateDeadTemplates: false));
        Assert.False(linkedIo.HasErrors, string.Join("; ", linkedIo.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.Empty(linkedIo.Container!.Imports);
        Assert.True(IsaValidator.Validate(linkedIo.Container!, new ValidationOptions(VerifyContentHashes: true)).IsSuccess);
    }

    [Fact]
    public void Std_Bytes_And_Std_Codec_Verify_Endian_Varint_FrameHeader_Crc32_And_Fnv1a()
    {
        const string driver = """
            import std/bytes as bytes
            import std/codec as codec

            func Main yields bool
                var buf = mut [0u8; 64]
                bytes.WriteU16Le(buf = borrow! buf, offset = 0, value = 0xBEEFu16)
                bytes.WriteU32Le(buf = borrow! buf, offset = 2, value = 0x1234_5678u32)
                bytes.WriteU64Le(buf = borrow! buf, offset = 8, value = 0x0123_4567_89AB_CDEFu64)

                let r16 = bytes.ReadU16Le(buf = buf, offset = 0)
                let r32 = bytes.ReadU32Le(buf = buf, offset = 2)
                let r64 = bytes.ReadU64Le(buf = buf, offset = 8)

                let ok_endian = ((r16 == 0xBEEFu16) and (r32 == 0x1234_5678u32)) and (r64 == 0x0123_4567_89AB_CDEFu64)
                let ok_hex_a = (bytes.HexNibble(nibble = 0u8) == 48u8) and (bytes.HexNibble(nibble = 15u8) == 102u8)
                let ok_hex_b = (bytes.FromHexNibble(ch = 65u8) == 10) and (bytes.FromHexNibble(ch = 122u8) == -1)
                let ok_hex = ok_hex_a and ok_hex_b

                var hdr_buf = mut [0u8; 64]
                let hdr = codec.FrameHeader with
                    magic = 0x4942_4E48u32
                    version = 1u16
                    flags = 0u16
                    payload_len = 256u32
                end
                let written = codec.EncodeFrameHeader(buf = borrow! hdr_buf, header = hdr)
                let decoded = codec.DecodeFrameHeader(buf = hdr_buf)
                let ok_hdr_a = (written == 12) and codec.CheckMagicAndVersion(buf = hdr_buf, expected_magic = 0x4942_4E48u32, expected_version = 1u16)
                let ok_hdr = ok_hdr_a and (decoded.payload_len == 256u32)

                var var_buf = mut [0u8; 64]
                let v_len = codec.EncodeVarintU64(buf = borrow! var_buf, offset = 0, value = 0x1234_5678_9ABC_DEF0u64)
                let (v_val, v_read) = codec.DecodeVarintU64(buf = var_buf, offset = 0)
                let ok_varint = (v_len == v_read) and (v_val == 0x1234_5678_9ABC_DEF0u64)

                // Standard IEEE CRC-32 test vector: "123456789" -> 0xCBF43926
                var crc_buf = mut [0u8; 64]
                crc_buf[0] = 49u8
                crc_buf[1] = 50u8
                crc_buf[2] = 51u8
                crc_buf[3] = 52u8
                crc_buf[4] = 53u8
                crc_buf[5] = 54u8
                crc_buf[6] = 55u8
                crc_buf[7] = 56u8
                crc_buf[8] = 57u8
                let crc = codec.Crc32Checksum(buf = crc_buf, length = 9)

                // Standard FNV-1a 64-bit test vector: "foobar" -> 0x85944171F73967E8
                var fnv_buf = mut [0u8; 64]
                fnv_buf[0] = 102u8
                fnv_buf[1] = 111u8
                fnv_buf[2] = 111u8
                fnv_buf[3] = 98u8
                fnv_buf[4] = 97u8
                fnv_buf[5] = 114u8
                let fnv = codec.Fnv1aHash64(buf = fnv_buf, length = 6)

                let cmp_eq = bytes.CompareBytes(a = crc_buf, b = crc_buf, length = 9) == 0
                let cmp_lt = bytes.CompareBytes(a = crc_buf, b = fnv_buf, length = 6) < 0

                ret (((ok_endian and ok_hex) and (ok_hdr and ok_varint)) and ((crc == 0xCBF4_3926u32) and (fnv == 0x8594_4171_F739_67E8u64))) and (cmp_eq and cmp_lt)
            end
            """;

        var result = Assert.IsType<BoolValue>(EvalWithStdlib(driver));
        Assert.True(result.Value);

        var compiled = VerdandiStdlibCatalog.CompileWithStdlib(driver);
        Assert.False(compiled.HasErrors, string.Join("; ", compiled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(compiled.LinkedResult?.Container);
        Assert.True(IsaValidator.Validate(compiled.LinkedResult!.Container!, new ValidationOptions(VerifyContentHashes: true)).IsSuccess);
    }

    [Fact]
    public void Std_Collections_Verify_RingBuf_HashTable_S3Fifo_And_BinarySearch()
    {
        const string driver = """
            import std/collections as col

            func Main yields bool
                let rb = col.NewRingBuf16()
                let (empty_ok, empty_val) = rb.Pop()
                var i : u64 = 1u64
                while i <= 16u64 do
                    let pushed = rb.Push(value = i * 10u64)
                    if not pushed then
                        ret false
                    end
                    i = i + 1u64
                end
                let overflow_push = rb.Push(value = 999u64)
                let (ok1, p1) = rb.Pop()
                let (ok2, p2) = rb.Pop()
                let wrap_push = rb.Push(value = 777u64)
                let ok_rb_a = ((not empty_ok) and (empty_val == 0u64)) and ((not overflow_push) and wrap_push)
                let ok_rb_b = ((ok1 and (p1 == 10u64)) and (ok2 and (p2 == 20u64))) and (rb.Len() == 15)
                let ok_rb = ok_rb_a and ok_rb_b

                let ht = col.NewHashTable16()
                var hk : u64 = 1u64
                while hk <= 16u64 do
                    let ins = ht.Insert(key = hk * 17u64, value = hk * 100u64)
                    if not ins then
                        ret false
                    end
                    hk = hk + 1u64
                end
                let full_insert = ht.Insert(key = 9999u64, value = 1u64)
                let upd_existing = ht.Insert(key = 17u64, value = 1111u64)
                let rem_ok = ht.Remove(key = 34u64)
                let rem_miss = ht.Remove(key = 9999u64)
                let (f1, v1) = ht.Lookup(key = 17u64)
                let (f2, _) = ht.Lookup(key = 34u64)
                let (f3, v3) = ht.Lookup(key = 272u64)
                let reinsert = ht.Insert(key = 9999u64, value = 4242u64)
                let (f4, v4) = ht.Lookup(key = 9999u64)
                let ok_ht_a = ((not full_insert) and upd_existing) and ((rem_ok and (not rem_miss)) and (ht.Len() == 16))
                let ok_ht_b = ((f1 and (v1 == 1111u64)) and ((not f2) and (f3 and (v3 == 1600u64)))) and (reinsert and (f4 and (v4 == 4242u64)))
                let ok_ht = ok_ht_a and ok_ht_b

                let s3 = col.NewS3Fifo(small_cap = 2, main_cap = 4, ghost_cap = 4)
                let q0 = s3.Admit(in_ghost = false)
                let q1 = s3.Admit(in_ghost = false)
                let q2 = s3.Admit(in_ghost = false)
                let ghost_before = s3.ghost_len
                let q3 = s3.Admit(in_ghost = true)
                s3.RecordHit()
                let ok_s3_a = ((q0 == 0) and (q1 == 0)) and ((q2 == 0) and (q3 == 1))
                let ok_s3_b = (((s3.evictions == 1u64) and (ghost_before == 1)) and ((s3.ghost_len == 0) and (s3.hits == 1u64)))
                let ok_s3 = ok_s3_a and ok_s3_b

                var sorted = mut [0u64; 16]
                sorted[0] = 5u64
                sorted[1] = 12u64
                sorted[2] = 27u64
                sorted[3] = 44u64
                sorted[4] = 100u64
                let idx_hit = col.BinarySearchU64(arr = sorted, count = 5, target = 27u64)
                let idx_miss = col.BinarySearchU64(arr = sorted, count = 5, target = 28u64)
                let ok_bs = (idx_hit == 2) and (idx_miss == -1)

                ret (ok_rb and ok_ht) and (ok_s3 and ok_bs)
            end
            """;

        var result = Assert.IsType<BoolValue>(EvalWithStdlib(driver));
        Assert.True(result.Value);
    }

    [Fact]
    public void Std_Math_Trig_Accuracy_Is_Under_1e5_Over_MinusPi_To_Pi()
    {
        const string driver = """
            import std/math as math

            func Main yields f64
                let pi = math.Pi()
                var max_err : f64 = 0.0
                var k : i32 = -32
                while k <= 32 do
                    let angle = (k.ToF64() / 32.0) * pi
                    let s = math.Sin(angle = angle)
                    let c = math.Cos(angle = angle)
                    let pythag_err = (((s * s) + (c * c)) - 1.0).Abs()
                    if pythag_err > max_err then
                        max_err = pythag_err
                    end
                    k = k + 1
                end
                ret max_err
            end
            """;

        var pythagErr = Assert.IsType<FloatValue>(EvalWithStdlib(driver)).Value;
        Assert.True(pythagErr < 1e-6, $"Pythagorean identity error {pythagErr} exceeded 1e-6.");

        // Verify Sin, Cos, Tan, Atan2 against .NET System.Math across dense points in [-pi, pi].
        double[] angles = [-Math.PI, -2.5, -Math.PI / 2.0, -1.0, -0.35, 0.0, 0.35, 1.0, Math.PI / 2.0, 2.5, Math.PI];
        foreach (var angle in angles)
        {
            var angleLiteral = angle.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            if (!angleLiteral.Contains('.', StringComparison.Ordinal) && !angleLiteral.Contains('E', StringComparison.OrdinalIgnoreCase))
            {
                angleLiteral += ".0";
            }

            var probe = $$"""
                import std/math as math
                func Main yields (f64, f64, f64)
                    let a : f64 = {{angleLiteral}}
                    let s = math.Sin(angle = a)
                    let c = math.Cos(angle = a)
                    let at = math.Atan2(y = s, x = c)
                    ret (s, c, at)
                end
                """;
            var tup = Assert.IsType<TupleValue>(EvalWithStdlib(probe));
            var sinVal = Assert.IsType<FloatValue>(tup.Elements[0]).Value;
            var cosVal = Assert.IsType<FloatValue>(tup.Elements[1]).Value;
            var atan2Val = Assert.IsType<FloatValue>(tup.Elements[2]).Value;

            Assert.True(Math.Abs(sinVal - Math.Sin(angle)) < 1e-6, $"Sin({angle}) error: got {sinVal}, expected {Math.Sin(angle)}");
            Assert.True(Math.Abs(cosVal - Math.Cos(angle)) < 1e-6, $"Cos({angle}) error: got {cosVal}, expected {Math.Cos(angle)}");
            if (Math.Abs(Math.Abs(angle) - Math.PI) > 1e-3)
            {
                Assert.True(Math.Abs(atan2Val - angle) < 1e-5, $"Atan2(sin, cos) for {angle}: got {atan2Val}");
            }
        }

        // Also verify Tan accuracy away from +/-pi/2 singularities.
        double[] tanAngles = [-1.2, -0.75, -0.25, 0.0, 0.25, 0.75, 1.2];
        foreach (var angle in tanAngles)
        {
            var angleLit = angle.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            if (!angleLit.Contains('.', StringComparison.Ordinal))
            {
                angleLit += ".0";
            }

            var tanProbe = $$"""
                import std/math as math
                func Main yields f64
                    ret math.Tan(angle = {{angleLit}})
                end
                """;
            var tanVal = Assert.IsType<FloatValue>(EvalWithStdlib(tanProbe)).Value;
            Assert.True(Math.Abs(tanVal - Math.Tan(angle)) < 1e-5, $"Tan({angle}) error: got {tanVal}, expected {Math.Tan(angle)}");
        }
    }

    [Fact]
    public void Std_Math_JulianDate_Matches_Exact_Proleptic_Gregorian_Test_Vectors()
    {
        const string driver = """
            import std/math as math

            func Main yields bool
                // 1. Unix epoch: 1970-01-01 00:00:00 UTC -> JDN 2440587, frac = 43_200_000_000_000 ns
                let jd_unix = math.JulianDateFromUnixNs(unix_ns = 0i64)
                let g_unix = math.JulianDateToGregorianUtc(jd = jd_unix)
                let ok_unix_a = (jd_unix.jdn == 2_440_587i64) and (jd_unix.day_fraction_ns == 43_200_000_000_000u64)
                let ok_unix_b = ((g_unix.year == 1970i64) and (g_unix.month == 1)) and ((g_unix.day == 1) and (g_unix.hour == 0))
                let ok_unix = ok_unix_a and ok_unix_b

                // 2. J2000.0: 2000-01-01 12:00:00 UTC -> JDN 2451545, frac = 0 ns
                let jd_j2000 = math.JulianDateFromGregorianUtc(year = 2000i64, month = 1, day = 1, hour = 12, minute = 0, second = 0, nanosecond = 0i64)
                let g_j2000 = math.JulianDateToGregorianUtc(jd = jd_j2000)
                let ok_j2000_a = (jd_j2000.jdn == 2_451_545i64) and (jd_j2000.day_fraction_ns == 0u64)
                let ok_j2000_b = ((g_j2000.year == 2000i64) and (g_j2000.month == 1)) and ((g_j2000.day == 1) and (g_j2000.hour == 12))
                let ok_j2000 = ok_j2000_a and ok_j2000_b

                // 3. Leap day 2024-02-29 23:59:59.999999999 UTC exact round-trip including Unix ns
                let jd_leap = math.JulianDateFromGregorianUtc(year = 2024i64, month = 2, day = 29, hour = 23, minute = 59, second = 59, nanosecond = 999_999_999i64)
                let g_leap = math.JulianDateToGregorianUtc(jd = jd_leap)
                let unix_leap = math.JulianDateToUnixNs(jd = jd_leap)
                let jd_leap_rt = math.JulianDateFromUnixNs(unix_ns = unix_leap)
                let ok_leap_a = ((g_leap.year == 2024i64) and (g_leap.month == 2)) and ((g_leap.day == 29) and (g_leap.nanosecond == 999_999_999i64))
                let ok_leap_b = (jd_leap_rt.jdn == jd_leap.jdn) and (jd_leap_rt.day_fraction_ns == jd_leap.day_fraction_ns)
                let ok_leap = ok_leap_a and ok_leap_b

                // 4. Hermjoll spec date 2026-12-11 20:48:17.123456789 UTC
                let jd_now = math.JulianDateFromGregorianUtc(year = 2026i64, month = 12, day = 11, hour = 20, minute = 48, second = 17, nanosecond = 123_456_789i64)
                let g_now = math.JulianDateToGregorianUtc(jd = jd_now)
                let ok_now_a = ((g_now.year == 2026i64) and (g_now.month == 12)) and ((g_now.day == 11) and (g_now.hour == 20))
                let ok_now_b = ((g_now.minute == 48) and (g_now.second == 17)) and (g_now.nanosecond == 123_456_789i64)
                let ok_now = ok_now_a and ok_now_b

                // 5. Negative Unix ns (Apollo 11: 1969-07-20 20:17:40 UTC) & BCE astronomical year (-44 = 45 BCE)
                let jd_apollo = math.JulianDateFromGregorianUtc(year = 1969i64, month = 7, day = 20, hour = 20, minute = 17, second = 40, nanosecond = 0i64)
                let unix_apollo = math.JulianDateToUnixNs(jd = jd_apollo)
                let jd_apollo_rt = math.JulianDateFromUnixNs(unix_ns = unix_apollo)
                let g_apollo = math.JulianDateToGregorianUtc(jd = jd_apollo_rt)
                let ok_apollo = (unix_apollo < 0i64) and (((g_apollo.year == 1969i64) and (g_apollo.month == 7)) and ((g_apollo.day == 20) and (g_apollo.second == 40)))

                let jd_bce = math.JulianDateFromGregorianUtc(year = -44i64, month = 3, day = 15, hour = 12, minute = 0, second = 0, nanosecond = 0i64)
                let g_bce = math.JulianDateToGregorianUtc(jd = jd_bce)
                let ok_bce = ((g_bce.year == -44i64) and (g_bce.month == 3)) and ((g_bce.day == 15) and (g_bce.hour == 12))

                // 6. Century leap day 2000-02-29 00:00:00 UTC and unix_ns = -1 (1969-12-31 23:59:59.999999999 UTC)
                let jd_2000_leap = math.JulianDateFromGregorianUtc(year = 2000i64, month = 2, day = 29, hour = 0, minute = 0, second = 0, nanosecond = 0i64)
                let g_2000_leap = math.JulianDateToGregorianUtc(jd = jd_2000_leap)
                let ok_2000_leap = ((g_2000_leap.year == 2000i64) and (g_2000_leap.month == 2)) and ((g_2000_leap.day == 29) and (g_2000_leap.hour == 0))

                let jd_neg1 = math.JulianDateFromUnixNs(unix_ns = -1i64)
                let g_neg1 = math.JulianDateToGregorianUtc(jd = jd_neg1)
                let ok_neg1_a = ((g_neg1.year == 1969i64) and (g_neg1.month == 12)) and ((g_neg1.day == 31) and (g_neg1.hour == 23))
                let ok_neg1_b = ((g_neg1.minute == 59) and (g_neg1.second == 59)) and (g_neg1.nanosecond == 999_999_999i64)
                let ok_neg1 = (ok_neg1_a and ok_neg1_b) and (math.JulianDateToUnixNs(jd = jd_neg1) == -1i64)

                ret (((ok_unix and ok_j2000) and (ok_leap and ok_now)) and (ok_apollo and ok_bce)) and (ok_2000_leap and ok_neg1)
            end
            """;

        var result = Assert.IsType<BoolValue>(EvalWithStdlib(driver));
        Assert.True(result.Value);

        // Negative control: invalid Gregorian month triggers `needs` ContractViolation!
        const string badDate = """
            import std/math as math
            func Main yields i64
                let jd = math.JulianDateFromGregorianUtc(year = 2026i64, month = 13, day = 1, hour = 0, minute = 0, second = 0, nanosecond = 0i64)
                ret jd.jdn
            end
            """;
        var nsSources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [VerdandiStdlibCatalog.MathNamespace] = VerdandiStdlibCatalog.MathSource,
            ["main"] = badDate,
        };
        var fe = FrontendPipeline.CompileMultiNamespace(nsSources, "main", new FrontendOptions("main", ComputeHashes: false));
        Assert.False(fe.HasErrors);
        var evalBad = Verdandi.Interpreter.Eval.VerdandiEvaluator.Evaluate(IrLowerer.Lower(fe), "Main");
        Assert.False(evalBad.Succeeded);
        Assert.Equal("ContractViolation", evalBad.UnhandledEffect?.EffectName);
    }

    [Fact]
    public void Std_Math_Vec_Quat_And_Mat4_Work_Correctly()
    {
        const string driver = """
            import std/math as math

            func Main yields bool
                let a = math.Vec3 with x = 1.0, y = 0.0, z = 0.0 end
                let b = math.Vec3 with x = 0.0, y = 1.0, z = 0.0 end
                let c = a.Cross(other = b)
                let ok_cross = ((c.x == 0.0) and (c.y == 0.0)) and (c.z == 1.0)

                let v2 = math.Vec2 with x = 3.0, y = 4.0 end
                let ok_v2 = (v2.Length() - 5.0).Abs() < 1.0e-9

                let id = math.Mat4Identity()
                let v4 = math.Vec4 with x = 2.0, y = 3.0, z = 4.0, w = 1.0 end
                let mv = id.MulVec4(v = v4)
                let ok_mat = ((mv.x == 2.0) and (mv.y == 3.0)) and ((mv.z == 4.0) and (mv.w == 1.0))

                let q1 = math.Quat with x = 0.0, y = 0.0, z = 0.0, w = 2.0 end
                let qn = q1.Normalize()
                let ok_q = (qn.w - 1.0).Abs() < 1.0e-9

                ret (ok_cross and ok_v2) and (ok_mat and ok_q)
            end
            """;

        var result = Assert.IsType<BoolValue>(EvalWithStdlib(driver));
        Assert.True(result.Value);
    }

    [Fact]
    public void Std_Io_Exposes_All_Nine_Hardware_DeviceKinds_And_CommandIds()
    {
        var driver = $$"""
            import std/io as io

            func Main yields bool
                let k1 = ((io.DeviceKindDirectory() == 0x0000u16) and (io.DeviceKindClock() == 0x0001u16)) and ((io.DeviceKindDisplay() == 0x0002u16) and (io.DeviceKindInput() == 0x0003u16))
                let k2 = ((io.DeviceKindNic() == 0x0004u16) and (io.DeviceKindEntropy() == 0x0005u16)) and (((io.DeviceKindDisk() == 0x0006u16) and (io.DeviceKindAudioDsp() == 0x0007u16)) and (io.DeviceKindCrypto() == 0x0008u16))
                let kinds_ok = k1 and k2

                let c1 = ((io.CmdDisplaySubmitCommandList() == 0x0106u64) and (io.CmdNicTransmitBuffer() == 0x0305u64)) and ((io.CmdDiskGetInfo() == {{DiskCommandIds.GetDiskInfo}}u64) and (io.CmdDiskReadBlocks() == {{DiskCommandIds.ReadBlocks}}u64))
                let c2 = ((io.CmdDiskWriteBlocks() == {{DiskCommandIds.WriteBlocks}}u64) and (io.CmdDiskFlushBarrier() == {{DiskCommandIds.FlushBarrier}}u64)) and ((io.CmdDiskTrimBlocks() == {{DiskCommandIds.TrimBlocks}}u64) and (io.CmdAudioCreateNode() == 0x0405u64))
                let c3 = ((io.CmdEntropyGetInfo() == {{EntropyCommandIds.GetEntropyInfo}}u64) and (io.CmdEntropyGetRandom() == {{EntropyCommandIds.GetRandomBytes}}u64)) and ((io.CmdCryptoGetInfo() == {{CryptoCommandIds.GetCryptoInfo}}u64) and (io.CmdCryptoSha256() == {{CryptoCommandIds.Sha256}}u64))
                let c4 = ((io.CmdCryptoAeadSeal() == {{CryptoCommandIds.ChaCha20Poly1305Seal}}u64) and (io.CmdCryptoEd25519Verify() == {{CryptoCommandIds.Ed25519Verify}}u64)) and ((io.CmdCryptoMlKemKeygen() == {{CryptoCommandIds.MlKem768Keygen}}u64) and (io.CmdCryptoArgon2id() == {{CryptoCommandIds.Argon2idDerive}}u64))
                let cmds_ok = (c1 and c2) and (c3 and c4)

                ret kinds_ok and cmds_ok
            end
            """;

        var result = Assert.IsType<BoolValue>(EvalWithStdlib(driver, includeIo: true));
        Assert.True(result.Value);
    }
}
