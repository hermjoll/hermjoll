using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Xunit;

namespace Verdandi.Compiler.Tests;

public sealed class ExamplesAndDeterminismTests
{
    private static string FindExamplesDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "examples", "verdandi");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate examples/verdandi directory from test base directory.");
    }

    [Theory]
    [InlineData("01_wirthian_and_named_args.vrd")]
    [InlineData("02_types_unions_singletons_tuples.vrd")]
    [InlineData("03_linearity_mutability_borrowing.vrd")]
    [InlineData("04_effects_right_rail_defer.vrd")]
    [InlineData("05_actors_and_later.vrd")]
    public void All_Examples_Compile_Validate_And_RoundTrip_Lbc_And_Lasm(string fileName)
    {
        var path = Path.Combine(FindExamplesDirectory(), fileName);
        var source = File.ReadAllText(path);

        var options = new CompilerOptions(EmitDisassembly: true, ValidateOutput: true);
        var result = VerdandiCompiler.Compile(source, options, path);

        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(result.Container);
        Assert.NotNull(result.LinearGraph);
        Assert.NotNull(result.RegionTree);
        Assert.NotNull(result.Disassembly);
        Assert.False(result.LbcBytes.IsEmpty);
        Assert.NotEqual(ContentHash.Zero, result.ContainerHash);

        // 1. Strict IsaValidator pass (zero forged CAP nodes, exact-once wiring, arity <= 2, valid REF indices).
        var validation = IsaValidator.Validate(result.Container!);
        Assert.True(validation.IsSuccess, string.Join(Environment.NewLine, validation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        foreach (var tpl in result.Container!.Templates)
        {
            Assert.DoesNotContain(tpl.Nodes, static n => n.Kind == NodeKind.Cap);
        }

        // 2. Lossless .lbc decode -> re-encode byte-for-byte identity.
        var decoded = LbcCodec.Decode(result.LbcBytes.Span);
        Assert.True(decoded.IsSuccess);
        var reencoded = LbcCodec.Encode(decoded.Value!);
        Assert.True(reencoded.IsSuccess);
        Assert.Equal(result.LbcBytes.ToArray(), reencoded.Value!);
        Assert.Equal(result.ContainerHash, LbcCodec.ComputeContainerHash(reencoded.Value!));

        // 3. Lossless .lasm disassemble -> assemble -> validate -> re-encode identity.
        var assembled = LasmAssembler.Assemble(result.Disassembly!);
        Assert.True(assembled.IsSuccess, string.Join(Environment.NewLine, assembled.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var revalidated = IsaValidator.Validate(assembled.Value!);
        Assert.True(revalidated.IsSuccess);
        var lasmLbc = LbcCodec.Encode(assembled.Value!);
        Assert.True(lasmLbc.IsSuccess);
        Assert.Equal(result.LbcBytes.ToArray(), lasmLbc.Value!);
    }

    [Fact]
    public void Identical_Source_Produces_Byte_Identical_Lbc_And_Hash()
    {
        const string source = """
            func Add
                a : i32
                b : i32
            yields i32
                ret a + b
            end

            func Main yields i32
                ret Add(a = 20, b = 22)
            end
            """;

        var r1 = VerdandiCompiler.Compile(source);
        var r2 = VerdandiCompiler.Compile(source);

        Assert.False(r1.HasErrors);
        Assert.False(r2.HasErrors);
        Assert.Equal(r1.ContainerHash, r2.ContainerHash);
        Assert.Equal(r1.LbcBytes.ToArray(), r2.LbcBytes.ToArray());
    }

    [Fact]
    public void Handle_Block_And_Right_Rail_Sugar_Produce_Byte_Identical_Lbc()
    {
        const string structured = """
            effect Fail
            has
                op Boom
                    code : i32
                yields Never
            end

            func Work
                x : i32
            yields i32
            does Fail
                if x < 0 then
                    perform Fail.Boom(code = 99)
                end
                ret x + 1
            end

            func Main yields Any
                let res = handle
                    Work(x = -1)
                on Fail.Boom(code) then
                    ret code
                end
                ret res
            end
            """;

        const string rightRail = """
            effect Fail
            has
                op Boom
                    code : i32
                yields Never
            end

            func Work
                x : i32
            yields i32
            does Fail
                if x < 0 then
                    perform Fail.Boom(code = 99)
                end
                ret x + 1
            end

            func Main yields Any
                let res = Work(x = -1) \ on Fail.Boom(code)
                    \ ret code
                ret res
            end
            """;

        var r1 = VerdandiCompiler.Compile(structured);
        var r2 = VerdandiCompiler.Compile(rightRail);

        Assert.False(r1.HasErrors, string.Join(Environment.NewLine, r1.Diagnostics.Select(static d => d.Message)));
        Assert.False(r2.HasErrors, string.Join(Environment.NewLine, r2.Diagnostics.Select(static d => d.Message)));
        Assert.Equal(r1.ContainerHash, r2.ContainerHash);
        Assert.Equal(r1.LbcBytes.ToArray(), r2.LbcBytes.ToArray());
    }
}
