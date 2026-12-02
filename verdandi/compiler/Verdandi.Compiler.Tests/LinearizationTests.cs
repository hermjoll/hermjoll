using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Xunit;

namespace Verdandi.Compiler.Tests;

public sealed class LinearizationTests
{
    private static CompileResult CompileValid(string source, CompilerOptions? options = null)
    {
        var result = VerdandiCompiler.Compile(source, options ?? new CompilerOptions(EmitDisassembly: true));
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(result.Container);
        var val = IsaValidator.Validate(result.Container!);
        Assert.True(val.IsSuccess, string.Join(Environment.NewLine, val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        return result;
    }

    [Fact]
    public void Free_MultiUse_Emits_Labeled_Dup_And_Unused_Emits_Era()
    {
        const string source = """
            func Compute
                x : i32
                unused : i32
            yields i32
                let a = x + x
                let b = a + x
                ret b
            end
            """;

        var result = CompileValid(source);
        var tpl = result.Container!.Templates.Single(static t => t.Name == "Compute");

        var dupNodes = tpl.Nodes.Where(static n => n.Kind == NodeKind.Comb && n.SubOpOrLabel != 0).ToList();
        var eraNodes = tpl.Nodes.Where(static n => n.Kind == NodeKind.Era).ToList();

        Assert.True(dupNodes.Count >= 2, "Expected DUP_k chain for 3 uses of Free parameter x.");
        Assert.All(dupNodes, static d => Assert.InRange(d.SubOpOrLabel, (ushort)1, ushort.MaxValue));
        Assert.NotEmpty(eraNodes);
    }

    [Fact]
    public void Nested_Scopes_Use_Distinct_Dup_Labels()
    {
        const string source = """
            func Nested
                x : i32
            yields i32
                let a = x + x
                var out : i32 = a
                if x > 0 then
                    let y = x + 1
                    out = y + y
                else
                    out = 0
                end
                ret out
            end
            """;

        var result = CompileValid(source);
        var labels = result.Container!.Templates
            .SelectMany(static t => t.Nodes)
            .Where(static n => n.Kind == NodeKind.Comb && n.SubOpOrLabel != 0)
            .Select(static n => n.SubOpOrLabel)
            .Distinct()
            .ToList();

        Assert.True(labels.Count >= 2, "Nested scopes must allocate distinct 16-bit DUP labels.");
    }

    [Fact]
    public void Primitives_Checked_Arithmetic_Float_Bitwise_And_Num64_Lower_Correctly()
    {
        const string source = """
            func Ops
                a : i64
                b : u64
                f : f64
                f32v : f32
                u : u32
                flag : bool
            yields i32
                let big : i64 = a + a
                let ubig : u64 = b + b
                let fsum : f64 = (f + 1.5) - (f * 2.0)
                let fdiv : f64 = fsum / 2.0
                let fneg : f64 = -fdiv
                let f32sum : f32 = f32v + f32v
                let uops : u32 = ((u + u) - u) * u
                let udiv : u32 = (uops / u) % u
                let cmp1 : bool = (big < a) and (ubig >= b)
                let cmp2 : bool = (fneg <= 0.0) or (f32sum > f32v)
                let cmp3 : bool = (udiv != u) and (not flag)
                let neg : i32 = -7
                let ch = 'A'
                if cmp1 and (cmp2 or cmp3) then
                    ret neg
                else
                    ret 0
                end
            end
            """;

        var result = CompileValid(source);
        var allNodes = result.Container!.Templates.SelectMany(static t => t.Nodes).ToList();

        Assert.Contains(allNodes, static n => n.Kind == NodeKind.Num64 && n.SubOpOrLabel == (ushort)Num64SubKind.F64);
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.OpInt && n.SubOpOrLabel == (ushort)IntOp.AddChecked);
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.OpInt && n.SubOpOrLabel == (ushort)IntOp.UAddChecked);
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.OpFlt && n.SubOpOrLabel == (ushort)FltOp.Add);
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.OpFlt && n.SubOpOrLabel == (ushort)FltOp.Div);
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.OpBit && n.SubOpOrLabel == (ushort)BitOp.And);
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.OpBit && n.SubOpOrLabel == (ushort)BitOp.Or);
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.OpBit && n.SubOpOrLabel == (ushort)BitOp.Xor);
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.OpCmp);
    }

    [Fact]
    public void Strings_Emit_Deduplicated_64Byte_Aligned_Chunks()
    {
        const string source = """
            func Greet yields (string, string, string)
                let a = "hello hermjoll"
                let b = "hello hermjoll"
                let c = "laeradr interaction net processor with 64 byte aligned chunk data payload exceeding sixty four bytes!"
                ret (a, b, c)
            end
            """;

        var result = CompileValid(source);
        var chunks = result.Container!.ConstantChunks;

        Assert.Equal(2, chunks.Length);
        Assert.All(chunks, static c =>
        {
            Assert.True(c.Data.Length > 0);
            Assert.Equal(0, c.Data.Length % ConstantChunk.AlignmentBytes);
            Assert.Equal(ContentHash.ComputeSha256(c.Data.Span), c.ContentHash);
        });
        Assert.Equal(64, chunks[0].Data.Length);
        Assert.Equal(128, chunks[1].Data.Length);
    }

    [Fact]
    public void While_And_For_Loops_Emit_Tail_Recursive_Ref_Loop_Templates()
    {
        const string source = """
            func SumBoth
                n : i32
            yields i32
                var total : i32 = 0
                for i in 0..n do
                    total = total + i
                end
                var k : i32 = n
                while k > 0 do
                    total = total + k
                    k = k - 1
                end
                ret total
            end
            """;

        var result = CompileValid(source);
        var templates = result.Container!.Templates;

        Assert.Contains(templates, static t => t.Name.Contains("__for_", StringComparison.Ordinal));
        Assert.Contains(templates, static t => t.Name.Contains("__while_", StringComparison.Ordinal));
        Assert.Contains(templates.SelectMany(static t => t.Nodes), static n => n.Kind == NodeKind.Swi);
        Assert.Contains(templates.SelectMany(static t => t.Nodes), static n => n.Kind == NodeKind.Ref);
    }

    [Fact]
    public void Borrow_Statement_Tuple_Indexing_And_ErrDefer_Lower_Cleanly()
    {
        const string source = """
            effect AbortErr
            has
                op Stop yields Never
            end

            struct Box
            has
                v : i32 = 1
            end

            func Run
                fail : bool
            yields i32
            does AbortErr
                var b : mut Box = mut Box with v = 10 end
                let pair = (11, 22)
                let (p0, _) = pair
                errdefer
                    b = mut Box with v = 0 end
                end
                borrow! b as alias do
                    alias.v = 30
                end
                if fail then
                    perform AbortErr.Stop()
                end
                ret p0 + pair.1
            end
            """;

        var result = CompileValid(source);
        var allNodes = result.Container!.Templates.SelectMany(static t => t.Nodes).ToList();
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.Err && n.SubOpOrLabel >= ErrCodes.UserBase);
        Assert.Contains(allNodes, static n => n.Kind == NodeKind.Tag);
    }

    [Fact]
    public void Frontend_Errors_Propagate_Without_Emitting_Container()
    {
        const string broken = """
            func Bad yields i32
                ret unknown_symbol + 1
            end
            """;

        var result = VerdandiCompiler.Compile(broken);
        Assert.True(result.HasErrors);
        Assert.Null(result.Container);
        Assert.True(result.LbcBytes.IsEmpty);
        Assert.Equal(ContentHash.Zero, result.ContainerHash);
    }

    [Fact]
    public void Empty_Source_Produces_Valid_Empty_Container()
    {
        var result = CompileValid(string.Empty);
        Assert.Empty(result.Container!.Templates);
        Assert.Null(result.Container.EntryTemplateIndex);
        Assert.Equal(0, result.RegionTree!.TotalRegions);
    }
}
