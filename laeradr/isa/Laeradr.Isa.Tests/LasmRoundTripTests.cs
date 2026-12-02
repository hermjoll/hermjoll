using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Xunit;

namespace Laeradr.Isa.Tests;

public sealed class LasmRoundTripTests
{
    [Fact]
    public void AssembleDisassemble_SpecIncExampleRoundTripsLosslessly()
    {
        const string specLasm = """
            ; Example from docs/Specs/Laeradr/isa-encoding.md
            template @inc
              node n0 : OP_INT.ADD_CHECKED
              node n1 : IMM_I32(1)
              wire root.0 <-> n0.p
              wire n0.a0  <-> n1.p
              wire n0.a1  <-> root.1
            end
            """;

        var assembled = LasmAssembler.Assemble(specLasm);
        Assert.True(assembled.IsSuccess);
        var container = assembled.Value!;
        Assert.True(IsaValidator.Validate(container).IsSuccess);
        Assert.Single(container.Templates);
        Assert.Equal("inc", container.Templates[0].Name);
        Assert.Equal(2u, container.Templates[0].RootPortCount);

        var binary = LbcCodec.Encode(container);
        Assert.True(binary.IsSuccess);

        var decoded = LbcCodec.Decode(binary.Value!);
        Assert.True(decoded.IsSuccess);

        var lasm1 = LasmDisassembler.Disassemble(container);
        var lasm2 = LasmDisassembler.Disassemble(decoded.Value!);
        Assert.Equal(lasm1, lasm2);

        // Re-assembling canonical .lasm produces byte-for-byte identical .lbc!
        var reassembled = LasmAssembler.Assemble(lasm2);
        Assert.True(reassembled.IsSuccess);
        var reencoded = LbcCodec.Encode(reassembled.Value!);
        Assert.True(reencoded.IsSuccess);
        Assert.Equal(binary.Value!, reencoded.Value!);
    }

    [Fact]
    public void FullRoundTrip_AllNodeKindsImportsChunksSeamsAndForwardRefs()
    {
        var extHash = ContentHash.ComputeSha256("external-module"u8).ToHexString();
        var chunkHex = new string('a', 128); // 64 bytes of 0xAA

        var source = $$"""
            // Full coverage .lasm program with forward references and all node kinds
            import @ext_math #{{extHash}} : 2
            chunk @c0 hex "{{chunkHex}}"
            chunk @greeting str "Hello; // Laeradr!"
            entry @main

            template @main roots 2
              seam width=2 work=100 slots=30 hint=@together
              node n0  : CON
              node n1  : DUP(7)
              node n2  : DUP(65535)
              node n3  : REF(@helper)
              node n4  : REF(@helper, aux=2)
              node n5  : REF(#ext_math)
              node n6  : SWI
              node n7  : TAG(42)
              node n8  : NUM64.I64(-9000000000000)
              node n9  : NUM64.U64(18446744073709551615)
              node n10 : NUM64.F64(3.141592653589793)
              node n11 : NUM64.F64(0x7FF8000000000001)
              node n12 : ERR.OVERFLOW
              node n13 : ERR.DIV_BY_ZERO
              node n14 : ERR.CONTRACT_VIOLATION
              node n15 : ERR.REVOKED
              node n16 : ERR.USER(32768)
              node n17 : OP_INT.MUL_SAT
              node n18 : OP_BIT.POPCNT
              node n19 : OP_CMP.LT_S
              node n20 : OP_FLT.FMA
              node n21 : CHUNK.CONST(@c0)
              node n22 : CHUNK.LOAD_ELEM
              node n23 : CHUNK.SLICE(aux=1)
              node n24 : PROXY(tile=3, slot=1024, port=1)
              node n25 : EXT_MEM.LOAD_CHUNK
              node n26 : SEND
              node n27 : MERGE
              node n28 : CAP(target=7, gen=2, perms=15)
              node n29 : IMM_I8(-128)
              node n30 : IMM_I16(-32768)
              node n31 : IMM_I32(-2147483648)
              node n32 : IMM_U8(255)
              node n33 : IMM_U16(65535)
              node n34 : IMM_U32(4294967295)
              node n35 : IMM_F32(-0.5)
              node n36 : IMM_F32(0x7FC00001)
              node n37 : IMM_BOOL(true)
              node n38 : IMM_BOOL(false)
              node n39 : IMM_SINGLETON(9)
              node n40 : IMM_NONE
              node n41 : ERA
              wire root.0 <-> n0.p
              wire n0.a0 <-> n1.p
              wire n0.a1 <-> n2.p
              wire n1.a0 <-> n3.p
              wire n1.a1 <-> n4.p
              wire n2.a0 <-> n5.p
              wire n2.a1 <-> n6.p
              wire n3.a0 <-> n7.p
              wire n4.a0 <-> n8.p
              wire n4.a1 <-> n9.p
              wire n5.a0 <-> n10.p
              wire n6.a0 <-> n11.p
              wire n6.a1 <-> n12.p
              wire n7.a0 <-> n13.p
              wire n14.p <-> n15.p
              wire n16.p <-> n17.p
              wire n17.a0 <-> n18.p
              wire n17.a1 <-> n19.p
              wire n18.a0 <-> n20.p
              wire n18.a1 <-> n21.p
              wire n19.a0 <-> n22.p
              wire n19.a1 <-> n23.p
              wire n20.a0 <-> n24.p
              wire n20.a1 <-> n25.p
              wire n22.a0 <-> n26.p
              wire n22.a1 <-> n27.p
              wire n23.a0 <-> n28.p
              wire n24.a0 <-> n29.p
              wire n25.a0 <-> n30.p
              wire n25.a1 <-> n31.p
              wire n26.a0 <-> n32.p
              wire n26.a1 <-> n33.p
              wire n27.a0 <-> n34.p
              wire n27.a1 <-> n35.p
              wire n36.p <-> n37.p
              wire n38.p <-> n39.p
              wire n40.p <-> n41.p
              wire root.1 <-> root.1
              active n14 <-> n15
            end

            template @helper
              roots 2
              seam width=2 work=5 slots=2 hint=@spread
              node n0 : CHUNK.CONST(@greeting)
              node n1 : REF(@main)
              wire root.0 <-> n1.p
              wire n1.a0 <-> n0.p
              wire root.1 <-> root.1
            end
            """;

        // Fix self-loop wires on root.1 so we can also validate in privileged mode!
        source = source
            .Replace("wire n40.p <-> n41.p\n  wire root.1 <-> root.1", "wire n40.p <-> root.1\n  wire n41.p <-> n41.p", StringComparison.Ordinal)
            .Replace("wire n41.p <-> n41.p", "wire n41.p <-> n40.p", StringComparison.Ordinal);

        // Build a cleanly wired version of the full-coverage container.
        var cleanSource = $$"""
            import @ext_math #{{extHash}} : 2
            chunk @c0 hex "{{chunkHex}}"
            chunk @greeting str "Hello; // Laeradr!"
            entry @main

            template @main roots 2
              seam width=2 work=100 slots=42 hint=@together
              node n0  : CON
              node n1  : DUP(7)
              node n2  : DUP(65535)
              node n3  : REF(@helper)
              node n4  : REF(@helper, aux=2)
              node n5  : REF(#ext_math)
              node n6  : SWI
              node n7  : TAG(42)
              node n8  : NUM64.I64(-9000000000000)
              node n9  : NUM64.U64(18446744073709551615)
              node n10 : NUM64.F64(3.141592653589793)
              node n11 : NUM64.F64(0x7FF8000000000001)
              node n12 : ERR.OVERFLOW
              node n13 : ERR.DIV_BY_ZERO
              node n14 : ERR.CONTRACT_VIOLATION
              node n15 : ERR.REVOKED
              node n16 : ERR.USER(32768)
              node n17 : OP_INT.MUL_SAT
              node n18 : OP_BIT.POPCNT
              node n19 : OP_CMP.LT_S
              node n20 : OP_FLT.FMA
              node n21 : CHUNK.CONST(@c0)
              node n22 : CHUNK.LOAD_ELEM
              node n23 : CHUNK.SLICE(aux=1)
              node n24 : PROXY(tile=3, slot=1024, port=1)
              node n25 : EXT_MEM.LOAD_CHUNK
              node n26 : SEND
              node n27 : MERGE
              node n28 : CAP(target=7, gen=2, perms=15)
              node n29 : IMM_I8(-128)
              node n30 : IMM_I16(-32768)
              node n31 : IMM_I32(-2147483648)
              node n32 : IMM_U8(255)
              node n33 : IMM_U16(65535)
              node n34 : IMM_U32(4294967295)
              node n35 : IMM_F32(-0.5)
              node n36 : IMM_F32(0x7FC00001)
              node n37 : IMM_BOOL(true)
              node n38 : IMM_BOOL(false)
              node n39 : IMM_SINGLETON(9)
              node n40 : IMM_NONE
              node n41 : ERA
              wire root.0 <-> n0.p
              wire n0.a0 <-> n1.p
              wire n0.a1 <-> n2.p
              wire n1.a0 <-> n3.p
              wire n1.a1 <-> n4.p
              wire n2.a0 <-> n5.p
              wire n2.a1 <-> n6.p
              wire n3.a0 <-> n7.p
              wire n4.a0 <-> n8.p
              wire n4.a1 <-> n9.p
              wire n5.a0 <-> n10.p
              wire n6.a0 <-> n11.p
              wire n6.a1 <-> n12.p
              wire n7.a0 <-> n13.p
              wire n14.p <-> n15.p
              wire n16.p <-> n17.p
              wire n17.a0 <-> n18.p
              wire n17.a1 <-> n19.p
              wire n18.a0 <-> n20.p
              wire n18.a1 <-> n21.p
              wire n19.a0 <-> n22.p
              wire n19.a1 <-> n23.p
              wire n20.a0 <-> n24.p
              wire n20.a1 <-> n25.p
              wire n22.a0 <-> n26.p
              wire n22.a1 <-> n27.p
              wire n23.a0 <-> n28.p
              wire n24.a0 <-> n29.p
              wire n25.a0 <-> n30.p
              wire n25.a1 <-> n31.p
              wire n26.a0 <-> n32.p
              wire n26.a1 <-> n33.p
              wire n27.a0 <-> n34.p
              wire n27.a1 <-> n35.p
              wire n36.p <-> n37.p
              wire n38.p <-> n39.p
              wire n40.p <-> root.1
              wire n41.p <-> n14.p
            end

            template @helper
              roots 2
              seam width=2 work=5 slots=2 hint=@spread
              node n0 : CHUNK.CONST(@greeting)
              node n1 : REF(@main, aux=2)
              wire root.0 <-> n1.p
              wire n1.a0 <-> n0.p
              wire n1.a1 <-> root.1
            end
            """;

        // Adjust n14.p (wired twice above) cleanly: wire n41.p <-> n40.p? No, count total ports:
        // root.0, root.1 (2) + 42 nodes:
        // n0..n41 aux counts: 2+2+2+1+2+1+2+1+0*9+2+2+2+2+0+2+1+1+2+2+2+0*14 = 31 aux + 42 principal = 73 ports + 2 roots = 75 (odd!)
        // Add 1 root or remove n41 to make even (74 ports)! Let's remove n41? No, keep ERA and make roots 1!
        cleanSource = cleanSource
            .Replace("template @main roots 2", "template @main roots 1", StringComparison.Ordinal)
            .Replace("seam width=2 work=100 slots=42 hint=@together", "seam width=1 work=100 slots=42 hint=@together", StringComparison.Ordinal)
            .Replace("wire n40.p <-> root.1\n  wire n41.p <-> n14.p", "wire n40.p <-> n41.p\n  active n14 <-> n15", StringComparison.Ordinal);

        var assembled = LasmAssembler.Assemble(cleanSource);
        Assert.True(assembled.IsSuccess, string.Join('\n', assembled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var container = assembled.Value!;

        // Fails unprivileged validation due to CAP, passes privileged boot-image validation!
        var unpriv = IsaValidator.Validate(container, ValidationOptions.Default);
        Assert.False(unpriv.IsSuccess);
        Assert.Contains(unpriv.Diagnostics, d => d.Code == "VAL020");

        var priv = IsaValidator.Validate(container, ValidationOptions.PrivilegedBootImage);
        Assert.True(priv.IsSuccess, string.Join('\n', priv.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // Full lasm -> container -> binary -> container -> lasm round-trip!
        var lasm1 = LasmDisassembler.Disassemble(container);
        var bin1 = LbcCodec.Encode(container);
        Assert.True(bin1.IsSuccess);

        var decoded = LbcCodec.Decode(bin1.Value!);
        Assert.True(decoded.IsSuccess);

        var lasm2 = LasmDisassembler.Disassemble(decoded.Value!);
        Assert.Equal(lasm1, lasm2);

        var reassembled = LasmAssembler.Assemble(lasm2);
        Assert.True(reassembled.IsSuccess);
        var bin2 = LbcCodec.Encode(reassembled.Value!);
        Assert.True(bin2.IsSuccess);
        Assert.Equal(bin1.Value!, bin2.Value!);
    }

    [Theory]
    [InlineData("unknown_top_level", "ASM004")]
    [InlineData("entry bad", "ASM001")]
    [InlineData("entry @a\nentry @b", "ASM002")]
    [InlineData("entry @missing", "ASM006")]
    [InlineData("template @dup\nend\ntemplate @dup\nend", "ASM003")]
    [InlineData("template @unterminated\n  node n0 : ERA", "ASM005")]
    [InlineData("import @a", "ASM020")]
    [InlineData("import @a #0000000000000000000000000000000000000000000000000000000000000000\nimport @a #0000000000000000000000000000000000000000000000000000000000000000", "ASM021")]
    [InlineData("import badhash", "ASM022")]
    [InlineData("import #0000000000000000000000000000000000000000000000000000000000000000 : nope", "ASM023")]
    [InlineData("import #short", "ASM024")]
    [InlineData("chunk bad", "ASM030")]
    [InlineData("chunk @c0 str \"a\"\nchunk @c0 str \"b\"", "ASM031")]
    [InlineData("chunk @c0 hex notquoted", "ASM032")]
    [InlineData("chunk @c0 hex \"abc\"", "ASM033")]
    [InlineData("chunk @c0 hex \"zzzz\"", "ASM034")]
    [InlineData("chunk @c0 hex \"0011\"", "ASM035")]
    [InlineData("chunk @c0 str notquoted", "ASM036")]
    [InlineData("chunk @c0 bin \"00\"", "ASM037")]
    [InlineData("template bad", "ASM040")]
    [InlineData("template @t roots nope\nend", "ASM041")]
    [InlineData("template @t extra\nend", "ASM042")]
    [InlineData("template @t\n  roots nope\nend", "ASM010")]
    [InlineData("template @t\n  bogus\nend", "ASM011")]
    [InlineData("template @t\n  seam badprop\nend", "ASM050")]
    [InlineData("template @t\n  seam width=nope\nend", "ASM051")]
    [InlineData("template @t\n  seam work=nope\nend", "ASM052")]
    [InlineData("template @t\n  seam slots=nope\nend", "ASM053")]
    [InlineData("template @t\n  seam hint=@nope\nend", "ASM054")]
    [InlineData("template @t\n  seam foo=1\nend", "ASM055")]
    [InlineData("template @t\n  node bad\nend", "ASM060")]
    [InlineData("template @t\n  node n0 : ERA\n  node n0 : ERA\nend", "ASM061")]
    [InlineData("template @t\n  node n0 : DUP(0)\nend", "ASM062")]
    [InlineData("template @t\n  node n0 : TAG(nope)\nend", "ASM063")]
    [InlineData("template @t\n  node n0 : OP_INT.BOGUS\nend", "ASM064")]
    [InlineData("template @t\n  node n0 : OP_BIT.BOGUS\nend", "ASM064")]
    [InlineData("template @t\n  node n0 : OP_CMP.BOGUS\nend", "ASM064")]
    [InlineData("template @t\n  node n0 : OP_FLT.BOGUS\nend", "ASM064")]
    [InlineData("template @t\n  node n0 : EXT_MEM.BOGUS\nend", "ASM064")]
    [InlineData("template @t\n  node n0 : UNKNOWN_KIND\nend", "ASM065")]
    [InlineData("template @t\n  node n0 : REF(@t, aux=3)\nend", "ASM066")]
    [InlineData("template @t\n  node n0 : REF(bad)\nend", "ASM067")]
    [InlineData("template @t\n  node n0 : REF(@missing)\nend", "ASM068")]
    [InlineData("template @t\n  node n0 : REF(#missing)\nend", "ASM069")]
    [InlineData("template @t\n  node n0 : NUM64.I64(nope)\nend", "ASM070")]
    [InlineData("template @t\n  node n0 : ERR.USER(5)\nend", "ASM071")]
    [InlineData("template @t\n  node n0 : CHUNK.CONST(bad)\nend", "ASM072")]
    [InlineData("template @t\n  node n0 : CHUNK.CONST(@missing)\nend", "ASM073")]
    [InlineData("template @t\n  node n0 : CHUNK.BOGUS\nend", "ASM074")]
    [InlineData("template @t\n  node n0 : PROXY(tile=1)\nend", "ASM075")]
    [InlineData("template @t\n  node n0 : CAP(target=1)\nend", "ASM076")]
    [InlineData("template @t\n  node n0 : IMM_BOOL(maybe)\nend", "ASM077")]
    [InlineData("template @t\n  wire bad\nend", "ASM080")]
    [InlineData("template @t\n  wire bad <-> root.0\nend", "ASM081")]
    [InlineData("template @t\n  wire root.nope <-> root.0\nend", "ASM082")]
    [InlineData("template @t\n  wire missing.p <-> root.0\nend", "ASM083")]
    [InlineData("template @t\n  node n0 : ERA\n  wire n0.bad <-> root.0\nend", "ASM084")]
    [InlineData("template @t\n  active bad\nend", "ASM085")]
    [InlineData("template @t\n  active n0 <-> n1\nend", "ASM086")]
    public void Assemble_ReportsStructuredDiagnosticsOnSyntaxErrors(string source, string expectedCode)
    {
        var result = LasmAssembler.Assemble(source);
        Assert.False(result.IsSuccess);
        Assert.Contains(result.Diagnostics, d => d.Code == expectedCode);
    }
}
