using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Xunit;

namespace Verdandi.Compiler.Tests;

/// <summary>
/// Focused regression tests for all 8 semantic lowering bugs identified during the R2-03 code-review audit.
/// </summary>
public sealed class AuditRegressionTests
{
    private static readonly string[] LedgerMethodNames = ["Ledger__M0", "Ledger__M1", "Ledger__M2", "Ledger__M3"];

    private static CompileResult CompileAndValidate(string source)
    {
        var result = VerdandiCompiler.Compile(source, new CompilerOptions(EmitDisassembly: true));
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(result.Container);
        var val = IsaValidator.Validate(result.Container!);
        Assert.True(val.IsSuccess, string.Join(Environment.NewLine, val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        return result;
    }

    private static bool IsNodeWiredDirectlyToEra(NetTemplate tpl, uint nodeIndex)
    {
        foreach (var w in tpl.Wires)
        {
            if (!w.A.IsRoot && w.A.Index == nodeIndex && w.A.Slot == PortSlot.Principal
                && !w.B.IsRoot && tpl.Nodes[(int)w.B.Index].Kind == NodeKind.Era)
            {
                return true;
            }

            if (!w.B.IsRoot && w.B.Index == nodeIndex && w.B.Slot == PortSlot.Principal
                && !w.A.IsRoot && tpl.Nodes[(int)w.A.Index].Kind == NodeKind.Era)
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public void Audit1_Early_Return_And_Perform_In_NonExhaustive_If_Match_And_Loops_Are_Preserved_With_Defers()
    {
        const string source = """
            effect Bail
            has
                op Now yields Never
            end

            linear struct Lease
            has
                id : i32 = 1
                consume func Release yields None
                    ret None
                end
            end

            func EarlyIfAndLoop
                x : i32
            yields i32
            does Bail
                let lease = Lease with id = 7 end
                defer lease.Release() end

                if x < 0 then
                    perform Bail.Now()
                end
                if x == 0 then
                    ret 100
                end
                for i in 0..x do
                    if i == 3 then
                        ret 33
                    end
                end
                var k : i32 = x
                while k > 0 do
                    if k == 2 then
                        perform Bail.Now()
                    end
                    k = k - 1
                end
                ret x + 1
            end
            """;

        var result = CompileAndValidate(source);
        var templates = result.Container!.Templates;

        // Continuation & early-exit templates must be emitted for non-exhaustive early-ret/perform blocks.
        Assert.Contains(templates, static t => t.Name.Contains("__cont_", StringComparison.Ordinal));
        Assert.Contains(templates, static t => t.Name.Contains("__early_exit_", StringComparison.Ordinal));

        // No ERR node may ever be wired directly to an ERA node!
        var errCount = 0;
        foreach (var tpl in templates)
        {
            for (var i = 0; i < tpl.Nodes.Length; i++)
            {
                if (tpl.Nodes[i].Kind == NodeKind.Err)
                {
                    errCount++;
                    Assert.False(IsNodeWiredDirectlyToEra(tpl, (uint)i), $"ERR node {i} in '{tpl.Name}' was erased!");
                }
            }
        }

        Assert.True(errCount >= 2, "Expected both perform sites to preserve their ERR nodes.");

        // Enclosing defer (`Lease__Release`) must be referenced on both continuation and early-exit paths.
        var releaseIdx = templates.Select((t, idx) => (t.Name, idx)).Single(static p => p.Name == "Lease__Release").idx;
        var templatesCallingRelease = templates
            .Where(t => t.Nodes.Any(n => n.Kind == NodeKind.Ref && !RefTarget.IsExternal((uint)n.Payload) && RefTarget.GetIndex((uint)n.Payload) == (uint)releaseIdx))
            .Select(static t => t.Name)
            .ToList();
        Assert.Contains(templatesCallingRelease, static name => name.Contains("__early_ret_", StringComparison.Ordinal) || name.Contains("__early_abort_", StringComparison.Ordinal));
        Assert.Contains(templatesCallingRelease, static name => name.Contains("__cont_", StringComparison.Ordinal));

        // Re-audit check 1: both `for` and `while` loop step sub-trees must tail-call REF back to their loop template!
        var forLoopIdx = (uint)templates.Select((t, idx) => (t.Name, idx)).Single(static p =>
            p.Name.Contains("__for_", StringComparison.Ordinal)
            && !p.Name.Contains("__done_", StringComparison.Ordinal)
            && !p.Name.Contains("__step_", StringComparison.Ordinal)).idx;
        var whileLoopIdx = (uint)templates.Select((t, idx) => (t.Name, idx)).Single(static p =>
            p.Name.Contains("__while_", StringComparison.Ordinal)
            && !p.Name.Contains("__done_", StringComparison.Ordinal)
            && !p.Name.Contains("__step_", StringComparison.Ordinal)).idx;

        var forStepTailCalls = templates
            .Where(static t => t.Name.Contains("__for_", StringComparison.Ordinal) && t.Name.Contains("__step_", StringComparison.Ordinal))
            .SelectMany(static t => t.Nodes)
            .Any(n => n.Kind == NodeKind.Ref && !RefTarget.IsExternal((uint)n.Payload) && RefTarget.GetIndex((uint)n.Payload) == forLoopIdx);
        var whileStepTailCalls = templates
            .Where(static t => t.Name.Contains("__while_", StringComparison.Ordinal) && t.Name.Contains("__step_", StringComparison.Ordinal))
            .SelectMany(static t => t.Nodes)
            .Any(n => n.Kind == NodeKind.Ref && !RefTarget.IsExternal((uint)n.Payload) && RefTarget.GetIndex((uint)n.Payload) == whileLoopIdx);

        Assert.True(forStepTailCalls, "Expected `for` loop step sub-tree to contain a REF tail call back to the `for` loop template.");
        Assert.True(whileStepTailCalls, "Expected `while` loop step sub-tree to contain a REF tail call back to the `while` loop template.");
    }

    [Fact]
    public void Audit2_Handle_Uses_Tagged_Envelope_And_Dispatches_All_Clauses_Without_False_Int_Catch()
    {
        const string source = """
            effect EffA
            has
                op First
                    x : i32
                yields Never
                op Second
                    y : i32
                yields Never
            end

            effect EffB
            has
                op Third
                    z : i32
                yields Never
            end

            func MultiHandle
                sel : i32
            yields Any
                let r = handle
                    if sel == 1 then
                        perform EffA.First(x = 10)
                    elsif sel == 2 then
                        perform EffA.Second(y = 20)
                    elsif sel == 3 then
                        perform EffB.Third(z = 30)
                    else
                        ret 32768
                    end
                on EffA.First(x) then
                    ret x + 1
                on EffA.Second(y) then
                    ret y + 2
                on EffB.Third(z) then
                    ret z + 3
                end
                ret r
            end
            """;

        var result = CompileAndValidate(source);
        var templates = result.Container!.Templates;

        // All 3 clauses must have dedicated switch and clause templates.
        var clauseTemplates = templates.Where(static t => t.Name.Contains("__handle_clause_", StringComparison.Ordinal)).ToList();
        var swiTemplates = templates.Where(static t => t.Name.Contains("__handle_swi_", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, clauseTemplates.Count);
        Assert.Equal(3, swiTemplates.Count);

        // Inside handle_body and its branches, normal exits are wrapped with ImmU32(0) and direct performs emit tagged ImmU32(1) envelopes (no raw ERR).
        var bodyGroup = templates.Where(static t => t.Name.Contains("__handle_body_", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(bodyGroup);
        var bodyNodes = bodyGroup.SelectMany(static t => t.Nodes).ToList();
        Assert.DoesNotContain(bodyNodes, static n => n.Kind == NodeKind.Err);
        Assert.Contains(bodyNodes, static n => n.Kind == NodeKind.ImmU32 && n.Payload == 0);
        Assert.Contains(bodyNodes, static n => n.Kind == NodeKind.ImmU32 && n.Payload == 1);
    }

    [Fact]
    public void Audit3_Match_Uses_Uniform_Union_Tag_Discriminator_Not_Raw_Payload()
    {
        const string source = """
            singleton Empty
            has
                code : i32 = 0
            end

            typealias IntOrEmpty = (i32 | Empty)

            func MakeUnion
                flag : bool
            yields IntOrEmpty
                if flag then
                    ret 42
                else
                    ret Empty
                end
            end

            func Unwrap
                v : IntOrEmpty
            yields i32
                match v
                    case n : i32 then
                        ret n + 1
                    case Empty then
                        ret -1
                end
            end
            """;

        var result = CompileAndValidate(source);
        var templates = result.Container!.Templates;

        // Union injection branch (`if_then` returning 42 into IntOrEmpty) must pack CON(ImmU32(tag), ImmI32(42)).
        var thenTpl = templates.Single(static t => t.Name.StartsWith("MakeUnion__if_then_", StringComparison.Ordinal));
        Assert.Contains(thenTpl.Nodes, static n => n.Kind == NodeKind.ImmI32 && n.Payload == 42);
        Assert.Contains(thenTpl.Nodes, static n => n.Kind == NodeKind.ImmU32 && n.Payload > 0);
        Assert.Contains(thenTpl.Nodes, static n => n.Kind == NodeKind.Comb && n.SubOpOrLabel == 0);

        // Match dispatch template must unpack the union pair via CON and compare the ImmU32 discriminator tag via OpCmp(Eq).
        var matchSwi = templates.Single(static t => t.Name.StartsWith("Unwrap__match_swi_", StringComparison.Ordinal));
        var cmpNode = matchSwi.Nodes.Single(static n => n.Kind == NodeKind.OpCmp && n.SubOpOrLabel == (ushort)CmpOp.Eq);
        Assert.Equal(NodeKind.OpCmp, cmpNode.Kind);

        var expectedTag = matchSwi.Nodes.Single(static n => n.Kind == NodeKind.ImmU32).Payload;
        Assert.Contains(thenTpl.Nodes, n => n.Kind == NodeKind.ImmU32 && n.Payload == expectedTag);
    }

    [Fact]
    public void Audit4_ReadOnly_Method_On_Linear_Struct_ReturnThreads_Self()
    {
        const string source = """
            linear struct Token
            has
                id : i32 = 0
                func Peek yields i32
                    ret id
                end
                consume func Finish yields i32
                    ret id * 2
                end
            end

            func UseToken yields i32
                let tok = Token with id = 5 end
                let a = tok.Peek()
                let b = tok.Peek()
                let c = tok.Finish()
                ret (a + b) + c
            end
            """;

        var result = CompileAndValidate(source);
        var peekTpl = result.Container!.Templates.Single(static t => t.Name == "Token__Peek");

        // Token__Peek must untag `self`, DUP the read field, retag `self`, and pack (result, self) at root.1.
        Assert.True(peekTpl.Nodes.Count(static n => n.Kind == NodeKind.Tag) >= 2);
        Assert.Contains(peekTpl.Nodes, static n => n.Kind == NodeKind.Comb && n.SubOpOrLabel != 0);

        // Root.1 of Token__Peek must connect to a CON node packing (result, updatedSelf).
        var root1Wire = peekTpl.Wires.Single(static w => (w.A.IsRoot && w.A.Index == 1) || (w.B.IsRoot && w.B.Index == 1));
        var other = root1Wire.A.IsRoot ? root1Wire.B : root1Wire.A;
        Assert.False(other.IsRoot);
        Assert.Equal(NodeKind.Comb, peekTpl.Nodes[(int)other.Index].Kind);
        Assert.Equal((ushort)0, peekTpl.Nodes[(int)other.Index].SubOpOrLabel);
    }

    [Fact]
    public void Audit5_Actor_Mailbox_Dispatches_All_Methods_With_Dense_ZeroBased_Indices()
    {
        const string source = """
            actor Ledger
            has
                bal : i32 = 0
                mut func M0
                    x : i32
                yields None
                    bal = bal + x
                    ret None
                end
                mut func M1
                    x : i32
                yields None
                    bal = bal - x
                    ret None
                end
                mut func M2
                    x : i32
                yields None
                    bal = bal * x
                    ret None
                end
                consume func M3 yields i32
                    ret bal
                end
            end

            func Main yields i32
                let l : mut Ledger = mut Ledger with bal = 10 end
                l.M0(x = 5)
                l.M1(x = 2)
                l.M2(x = 3)
                ret l.M3()
            end
            """;

        var result = CompileAndValidate(source);
        var templates = result.Container!.Templates;

        // Every one of M0..M3 must be referenced by the Ledger__mailbox dispatch tree.
        var methodIndices = LedgerMethodNames
            .Select(name => (uint)templates.Select((t, i) => (t.Name, i)).Single(p => p.Name == name).i)
            .ToArray();

        var allRefTargets = templates
            .Where(static t => t.Name.StartsWith("Ledger__mailbox", StringComparison.Ordinal))
            .SelectMany(static t => t.Nodes)
            .Where(static n => n.Kind == NodeKind.Ref && !RefTarget.IsExternal((uint)n.Payload))
            .Select(static n => RefTarget.GetIndex((uint)n.Payload))
            .ToHashSet();

        foreach (var mIdx in methodIndices)
        {
            Assert.Contains(mIdx, allRefTargets);
        }

        // Main's SEND calls must use dense method tags 0, 1, 2, 3.
        var mainTpl = templates.Single(static t => t.Name == "Main");
        var mainImmTags = mainTpl.Nodes
            .Where(static n => n.Kind == NodeKind.ImmU32)
            .Select(static n => n.Payload)
            .ToHashSet();
        Assert.Contains(0UL, mainImmTags);
        Assert.Contains(1UL, mainImmTags);
        Assert.Contains(2UL, mainImmTags);
        Assert.Contains(3UL, mainImmTags);
    }

    [Fact]
    public void Audit6_Field_Assignment_Updates_Single_Field_And_Preserves_Struct_Tag()
    {
        const string source = """
            struct Point
            has
                x : i32 = 1
                y : i32 = 2
            end

            func MutateY yields i32
                var p : mut Point = mut Point with x = 10, y = 20 end
                p.y = 99
                ret p.x + p.y
            end
            """;

        var result = CompileAndValidate(source);
        var fn = result.Container!.Templates.Single(static t => t.Name == "MutateY");

        // Constructing Point (1 TAG), updating p.y (untag + retag = 2 TAGs), reading p.x and p.y (2 TAGs) => >= 5 TAGs with identical Point tag ID.
        var tagNodes = fn.Nodes.Where(static n => n.Kind == NodeKind.Tag).ToList();
        Assert.True(tagNodes.Count >= 5);
        Assert.Single(tagNodes.Select(static n => n.Payload).Distinct());
    }

    [Fact]
    public void Audit7_For_Loop_Over_Range_Variable_Unpacks_Start_End_And_IsInclusive()
    {
        const string source = """
            func SumDynRange
                r : Range
            yields i32
                var total : i32 = 0
                for i in r do
                    total = total + i
                end
                ret total
            end
            """;

        var result = CompileAndValidate(source);
        var forTpl = result.Container!.Templates.Single(static t =>
            t.Name.StartsWith("SumDynRange__for_", StringComparison.Ordinal)
            && !t.Name.Contains("__done_", StringComparison.Ordinal)
            && !t.Name.Contains("__step_", StringComparison.Ordinal));

        // Dynamic Range loop must compute `(i < limit) | (isInclusive & (i == limit))`.
        Assert.Contains(forTpl.Nodes, static n => n.Kind == NodeKind.OpCmp && n.SubOpOrLabel == (ushort)CmpOp.LtSigned);
        Assert.Contains(forTpl.Nodes, static n => n.Kind == NodeKind.OpCmp && n.SubOpOrLabel == (ushort)CmpOp.Eq);
        Assert.Contains(forTpl.Nodes, static n => n.Kind == NodeKind.OpBit && n.SubOpOrLabel == (ushort)BitOp.And);
        Assert.Contains(forTpl.Nodes, static n => n.Kind == NodeKind.OpBit && n.SubOpOrLabel == (ushort)BitOp.Or);
    }

    [Fact]
    public void Audit8_Mut_Func_With_AlwaysReturns_Branches_And_Method_With_BorrowMut_Param_Match_Arity()
    {
        const string source = """
            struct Acc
            has
                v : i32 = 0

                mut func ConditionalAdd
                    x : i32
                yields i32
                    if x > 0 then
                        v = v + x
                        ret v
                    else
                        ret v
                    end
                end

                mut func TransferTo
                    dst : borrow! Acc
                    amt : i32
                yields i32
                    v = v - amt
                    let added = dst.ConditionalAdd(x = amt)
                    ret added
                end
            end

            func Main yields (i32, i32)
                var a : mut Acc = mut Acc with v = 50 end
                var b : mut Acc = mut Acc with v = 10 end
                let moved = a.TransferTo(dst = borrow! b, amt = 15)
                ret (moved, a.v + b.v)
            end
            """;

        var result = CompileAndValidate(source);
        var templates = result.Container!.Templates;

        // Both alwaysReturns branches of `mut func ConditionalAdd` must pack (result, updatedSelf) into a CON at root.1.
        ReadOnlySpan<string> branchPrefixes = ["Acc__ConditionalAdd__if_then_", "Acc__ConditionalAdd__if_else_"];
        foreach (var suffix in branchPrefixes)
        {
            var prefix = suffix;
            var branch = templates.Single(t => t.Name.StartsWith(prefix, StringComparison.Ordinal));
            var root1Wire = branch.Wires.Single(static w => (w.A.IsRoot && w.A.Index == 1) || (w.B.IsRoot && w.B.Index == 1));
            var other = root1Wire.A.IsRoot ? root1Wire.B : root1Wire.A;
            Assert.False(other.IsRoot);
            Assert.Equal(NodeKind.Comb, branch.Nodes[(int)other.Index].Kind);
            Assert.Equal((ushort)0, branch.Nodes[(int)other.Index].SubOpOrLabel);
        }

        // `Acc__TransferTo` return-threads 2 mutable targets (`self` and `dst`), so root.1 packs a 3-element CON tree.
        var transfer = templates.Single(static t => t.Name == "Acc__TransferTo");
        var tRoot1Wire = transfer.Wires.Single(static w => (w.A.IsRoot && w.A.Index == 1) || (w.B.IsRoot && w.B.Index == 1));
        var tOther = tRoot1Wire.A.IsRoot ? tRoot1Wire.B : tRoot1Wire.A;
        Assert.False(tOther.IsRoot);
        Assert.Equal(NodeKind.Comb, transfer.Nodes[(int)tOther.Index].Kind);
        Assert.Equal((ushort)0, transfer.Nodes[(int)tOther.Index].SubOpOrLabel);
    }

    [Fact]
    public void Audit9_Early_Return_Does_Not_Run_ErrDefer_While_Abort_Runs_ErrDefer()
    {
        const string source = """
            effect Fail
            has
                op Stop yields Never
            end

            func OnErr yields None
                ret None
            end

            func OnAlways yields None
                ret None
            end

            func CheckDefers
                mode : i32
            yields i32
            does Fail
                defer OnAlways() end
                errdefer OnErr() end

                if mode == 1 then
                    ret 10
                elsif mode == 2 then
                    perform Fail.Stop()
                end
                ret 20
            end
            """;

        var result = CompileAndValidate(source);
        var templates = result.Container!.Templates;
        var onErrIdx = (uint)templates.Select((t, i) => (t.Name, i)).Single(static p => p.Name == "OnErr").i;
        var onAlwaysIdx = (uint)templates.Select((t, i) => (t.Name, i)).Single(static p => p.Name == "OnAlways").i;

        var earlyRet = templates.Single(static t => t.Name.StartsWith("CheckDefers__early_ret_", StringComparison.Ordinal));
        var earlyAbort = templates.Single(static t => t.Name.StartsWith("CheckDefers__early_abort_", StringComparison.Ordinal));

        Assert.Contains(earlyRet.Nodes, n => n.Kind == NodeKind.Ref && !RefTarget.IsExternal((uint)n.Payload) && RefTarget.GetIndex((uint)n.Payload) == onAlwaysIdx);
        Assert.DoesNotContain(earlyRet.Nodes, n => n.Kind == NodeKind.Ref && !RefTarget.IsExternal((uint)n.Payload) && RefTarget.GetIndex((uint)n.Payload) == onErrIdx);

        Assert.Contains(earlyAbort.Nodes, n => n.Kind == NodeKind.Ref && !RefTarget.IsExternal((uint)n.Payload) && RefTarget.GetIndex((uint)n.Payload) == onAlwaysIdx);
        Assert.Contains(earlyAbort.Nodes, n => n.Kind == NodeKind.Ref && !RefTarget.IsExternal((uint)n.Payload) && RefTarget.GetIndex((uint)n.Payload) == onErrIdx);
    }

    [Fact]
    public void Audit10_Mut_Func_On_Linear_Struct_Preserves_Self_When_Reading_Field()
    {
        const string source = """
            linear struct LinearCounter
            has
                n : i32 = 0
                mut func Inc
                    delta : i32
                yields i32
                    n = n + delta
                    ret n
                end
                consume func Close yields i32
                    ret n
                end
            end

            func Main yields (i32, i32)
                var c : mut LinearCounter = mut LinearCounter with n = 5 end
                let after = c.Inc(delta = 3)
                let final = c.Close()
                ret (after, final)
            end
            """;

        var result = CompileAndValidate(source);
        var incTpl = result.Container!.Templates.Single(static t => t.Name == "LinearCounter__Inc");

        // Reading `n` (untag+DUP+retag), updating `n` (untag+retag), and reading `n` again for `ret n` (untag+DUP+retag)
        // must keep `self` alive and pack `(result, updatedSelf)` into a CON at root.1.
        Assert.True(incTpl.Nodes.Count(static n => n.Kind == NodeKind.Tag) >= 4);
        var root1Wire = incTpl.Wires.Single(static w => (w.A.IsRoot && w.A.Index == 1) || (w.B.IsRoot && w.B.Index == 1));
        var other = root1Wire.A.IsRoot ? root1Wire.B : root1Wire.A;
        Assert.False(other.IsRoot);
        Assert.Equal(NodeKind.Comb, incTpl.Nodes[(int)other.Index].Kind);
        Assert.Equal((ushort)0, incTpl.Nodes[(int)other.Index].SubOpOrLabel);
    }

    [Fact]
    public void Audit11_TypeAlias_For_Union_Type_Expands_For_Union_Injection()
    {
        const string source = """
            singleton Missing
            has
                code : i32 = 404
            end

            typealias MaybeInt = (i32 | Missing)

            func InjectViaAlias yields i32
                let x : MaybeInt = 7
                match x
                    case v : i32 then
                        ret v
                    case Missing then
                        ret 0
                end
            end
            """;

        var result = CompileAndValidate(source);
        var fnTpl = result.Container!.Templates.Single(static t => t.Name == "InjectViaAlias");
        var matchSwi = result.Container!.Templates.Single(static t => t.Name.StartsWith("InjectViaAlias__match_swi_", StringComparison.Ordinal));

        // The union tag emitted in `let x : MaybeInt = 7` must match the tag checked by `match_swi`!
        var expectedTag = matchSwi.Nodes.Single(static n => n.Kind == NodeKind.ImmU32).Payload;
        Assert.Contains(fnTpl.Nodes, n => n.Kind == NodeKind.ImmU32 && n.Payload == expectedTag);
        Assert.Contains(fnTpl.Nodes, static n => n.Kind == NodeKind.ImmI32 && n.Payload == 7);
    }
}
