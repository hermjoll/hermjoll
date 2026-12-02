using System.Collections.Immutable;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler.Codegen;
using Verdandi.Compiler.Linearize;
using Verdandi.Compiler.Regions;
using Verdandi.Frontend;
using Verdandi.Frontend.Lexer;
using Verdandi.Frontend.Parser;
using Xunit;
using FrontendSeverity = Verdandi.Frontend.Lexer.DiagnosticSeverity;

namespace Verdandi.Compiler.Tests;

public sealed class CodegenAndEdgeCasesTests
{
    [Fact]
    public void Codegen_Surfaces_Validator_Errors_For_Forged_Cap_Node()
    {
        var forgedTpl = new LinearTemplate(
            Name: "forged",
            Role: LinearTemplateRole.Function,
            RootPortCount: 1,
            PlacementHint: PlacementHint.None,
            ParentTemplateIndex: -1,
            Nodes: [NodeDescriptor.Cap(1, 1, 1)],
            Wires: [new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))],
            ActivePairs: []);

        var graph = new LinearNetGraph(
            [forgedTpl],
            [],
            EntryTemplateIndex: 0,
            new Dictionary<string, int>(StringComparer.Ordinal) { ["forged"] = 0 });

        var emptyRegions = new RegionTree(
            new RegionNode("module", -1, SeamKind.Root, true, 0, 1, 1, PlacementHint.None, false, []),
            new Dictionary<int, SeamMetadata>(),
            0,
            0,
            0);

        var output = IsaCodeGenerator.Emit(graph, emptyRegions);
        Assert.Contains(output.Diagnostics, static d => d.Code == "VAL020" && d.Severity == CompilerDiagnosticSeverity.Error);
    }

    [Fact]
    public void Codegen_Surfaces_Encoder_Errors_For_Misaligned_Chunk()
    {
        var badChunk = new ConstantChunk(ContentHash.Zero, new byte[5], "bad");
        var graph = new LinearNetGraph(
            [],
            [badChunk],
            EntryTemplateIndex: null,
            new Dictionary<string, int>(StringComparer.Ordinal));
        var regions = RegionPartitioner.Partition(graph);

        var output = IsaCodeGenerator.Emit(graph, regions, new CompilerOptions(ValidateOutput: false));
        Assert.Contains(output.Diagnostics, static d => d.Code == "LBC103" && d.Severity == CompilerDiagnosticSeverity.Error);
        Assert.True(output.LbcBytes.IsEmpty);
    }

    [Fact]
    public void CompileFromFrontend_Maps_Warning_And_Info_Diagnostics()
    {
        var emptyUnit = new CompilationUnit("main", "test.vrd", [], [], TextSpan.Empty);
        var fe = new CompilationResult(
            emptyUnit,
            [
                new Diagnostic("W001", FrontendSeverity.Warning, "sample warning", TextSpan.Empty, "test.vrd"),
                new Diagnostic("I001", FrontendSeverity.Info, "sample info", TextSpan.Empty, "test.vrd"),
            ],
            new Dictionary<string, string>(StringComparer.Ordinal),
            string.Empty,
            Resolved: null,
            TypeChecked: null,
            Linearity: null);

        var result = VerdandiCompiler.CompileFromFrontend(fe);
        Assert.False(result.HasErrors);
        Assert.Equal(2, result.Diagnostics.Count);
        Assert.Equal(CompilerDiagnosticSeverity.Warning, result.Diagnostics[0].Severity);
        Assert.Equal("test.vrd", result.Diagnostics[0].SourcePath);
        Assert.Equal(1, result.Diagnostics[0].Line);
        Assert.Equal(1, result.Diagnostics[0].Column);
        Assert.Equal(CompilerDiagnosticSeverity.Info, result.Diagnostics[1].Severity);
    }

    [Fact]
    public void Empty_Actor_SingleMethod_Actor_And_Multiple_Needs_Clauses_Compile_Cleanly()
    {
        const string source = """
            actor EmptyActor
            has
                tag : i32 = 0
            end

            actor OneMethodActor
            has
                v : i32 = 1
                consume func Get yields i32
                    ret v
                end
            end

            singleton EmptySingleton
            has
                func Value yields i32
                    ret 7
                end
            end

            func Guarded
                a : i32
                b : i32
            needs
                a >= 0
                b > 0
            yields i32
                typealias LocalInt = i32
                let x : LocalInt = a + b
                ret x
            end

            func MatchTypeOnly
                val : (i32 | EmptySingleton)
            yields i32
                match val
                    case i32 then
                        ret 1
                    case _ then
                        ret EmptySingleton.Value()
                end
            end

            func Main yields i32
                let o = OneMethodActor with v = 5 end
                let g = Guarded(a = 2, b = 3)
                let m = MatchTypeOnly(val = EmptySingleton)
                ret (g + m) + o.Get()
            end
            """;

        var result = VerdandiCompiler.Compile(source, new CompilerOptions(EmitDisassembly: true));
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(result.Container);
        Assert.True(IsaValidator.Validate(result.Container!).IsSuccess);

        var allRegions = new List<RegionNode>();
        void Collect(RegionNode n)
        {
            allRegions.Add(n);
            foreach (var c in n.Children)
            {
                Collect(c);
            }
        }

        Collect(result.RegionTree!.Root);
        Assert.Contains(allRegions, static r => r.Name == "EmptyActor__mailbox" && r.IsHardSeam && r.BoundaryWidth == 2);
        Assert.Contains(allRegions, static r => r.Name == "OneMethodActor__mailbox" && r.IsHardSeam && r.PlacementHint == PlacementHint.None);
    }

    [Fact]
    public void Signed_Unsigned_Float_Comparisons_And_Default_Struct_Fields_Lower_Cleanly()
    {
        const string source = """
            struct Pair
            has
                a : i32 = 10
                b : i32 = 20
            end

            func CompareAll
                x : u32
                y : u32
                fa : f32
                fb : f32
            yields bool
                let p = Pair with a = 5 end
                let u1 = (x < y) and (x <= y)
                let u2 = (x > y) or (x >= y)
                let f1 = (fa == fb) and (fa != fb)
                let f2 = (fa < fb) or (fa >= fb)
                let negf = -fa
                let eqi = (p.a == 5) and (p.b != 0)
                ret ((u1 and u2) or (f1 and f2)) and (eqi and (negf <= fb))
            end
            """;

        var result = VerdandiCompiler.Compile(source);
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.True(IsaValidator.Validate(result.Container!).IsSuccess);

        var ops = result.Container!.Templates
            .SelectMany(static t => t.Nodes)
            .Where(static n => n.Kind == NodeKind.OpCmp)
            .Select(static n => (CmpOp)n.SubOpOrLabel)
            .ToHashSet();

        Assert.Contains(CmpOp.LtUnsigned, ops);
        Assert.Contains(CmpOp.LeUnsigned, ops);
        Assert.Contains(CmpOp.GtUnsigned, ops);
        Assert.Contains(CmpOp.GeUnsigned, ops);
        Assert.Contains(CmpOp.EqFloat, ops);
        Assert.Contains(CmpOp.NeFloat, ops);
        Assert.Contains(CmpOp.LtFloat, ops);
        Assert.Contains(CmpOp.LeFloat, ops);
        Assert.Contains(CmpOp.GeFloat, ops);
    }

    [Fact]
    public void Empty_Handle_And_Nested_Return_If_Lower_Cleanly()
    {
        const string source = """
            func Classify
                x : i32
            yields i32
                if x < 0 then
                    ret -1
                elsif x == 0 then
                    ret 0
                else
                    if x > 10 then
                        ret 2
                    else
                        ret 1
                    end
                end
            end

            struct Holder
            has
                v : i32 = 0
            end

            func BorrowReadOnly
                x : i32
            yields i32
                let h = Holder with v = x end
                var out : i32 = 0
                borrow h as r do
                    out = r.v + 1
                end
                ret out
            end
            """;

        var result = VerdandiCompiler.Compile(source);
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.True(IsaValidator.Validate(result.Container!).IsSuccess);
    }

    [Fact]
    public void Singleton_Implements_Interface_Range_Value_And_Large_Int64_Literal_Compile_Cleanly()
    {
        const string source = """
            interface IVal
            has
                func GetVal yields i32
            end

            singleton ConstVal
            has
                v : i32 = 9
            implements IVal
                func GetVal yields i32
                    ret v
                end
            end

            func SumRange
                r : Range
            yields i32
                var s : i32 = 0
                for i in r do
                    s = s + i
                end
                ret s
            end

            func Main yields i32
                let rng = 0..4
                let s = SumRange(r = rng)
                let big = 5000000000
                let k = ConstVal.GetVal()
                if big > 0 then
                    ret s + k
                else
                    ret k
                end
            end
            """;

        var result = VerdandiCompiler.Compile(source);
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.True(IsaValidator.Validate(result.Container!).IsSuccess);
        Assert.Contains(
            result.Container!.Templates.SelectMany(static t => t.Nodes),
            static n => n.Kind == NodeKind.Num64 && n.SubOpOrLabel == (ushort)Num64SubKind.I64);
    }

    [Fact]
    public void Named_Arg_Reordering_And_Multiple_Numeric_Subtypes_Lower_Cleanly()
    {
        const string source = """
            func Mix
                first : i32
                second : i32
                third : i32
            yields i32
                ret (first - second) + third
            end

            func Subtypes
                a : i8
                b : i16
                c : u8
                d : u16
                e : u32
            yields i32
                let r1 = Mix(third = 3, first = 1, second = 2)
                let x : bool = (a == a) and ((b == b) and ((c == c) and ((d == d) and (e == e))))
                if x then
                    ret r1
                else
                    ret 0
                end
            end
            """;

        var result = VerdandiCompiler.Compile(source, new CompilerOptions(FrontendOptions: new FrontendOptions(ComputeHashes: true)));
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.True(IsaValidator.Validate(result.Container!).IsSuccess);
    }

    [Fact]
    public void If_Without_Else_And_Tuple_Index_And_Rebinding_Lower_Cleanly()
    {
        const string source = """
            func Adjust
                x : i32
                flag : bool
            yields i32
                var acc : i32 = x
                if flag then
                    acc = acc + 10
                end
                let triple = (acc, 2, 3)
                let first = triple.0
                let last = triple.2
                ret first + last
            end
            """;

        var result = VerdandiCompiler.Compile(source);
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.True(IsaValidator.Validate(result.Container!).IsSuccess);
    }
}
