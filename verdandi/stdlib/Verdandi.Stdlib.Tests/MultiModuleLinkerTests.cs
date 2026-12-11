using System.Text;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;
using Xunit;

namespace Verdandi.Stdlib.Tests;

public sealed class MultiModuleLinkerTests
{
    [Fact]
    public void CompileProject_And_LbcLinker_Resolve_Diamond_Dag_Dedup_Dce_And_Preserve_Assets()
    {
        const string baseSrc = """
            func AddConst
                x : u64
            yields u64
                ret x + 7u64
            end

            func DeadHelper
                x : u64
            yields u64
                ret x + 999u64
            end

            func DupBodyA
                x : u64
            yields u64
                ret x.AddWrap(other = 1u64)
            end
            """;

        const string leftSrc = """
            import base

            func LeftCalc
                v : u64
            yields u64
                ret base.AddConst(x = v) + base.DupBodyA(x = v)
            end

            func DupBodyB
                x : u64
            yields u64
                ret x.AddWrap(other = 1u64)
            end
            """;

        const string rightSrc = """
            import base

            func RightCalc
                v : u64
            yields u64
                let tag = "HVGF-SHARED"
                ret base.AddConst(x = v) + tag.ByteLen().ToU64()
            end
            """;

        const string appSrc = """
            import left
            import right

            func Main yields u64
                let tag = "HVGF-SHARED"
                ret (left.LeftCalc(v = 10u64) + right.RightCalc(v = 20u64)) + (left.DupBodyB(x = 3u64) + tag.ByteLen().ToU64())
            end
            """;

        var modules = new[]
        {
            new VerdandiSourceModule("app", appSrc, "app.vrd", BundleKind: LbcBundleKind.App),
            new VerdandiSourceModule("right", rightSrc, "right.vrd"),
            new VerdandiSourceModule("left", leftSrc, "left.vrd"),
            new VerdandiSourceModule("base", baseSrc, "base.vrd"),
        };

        var fontBlob = Encoding.UTF8.GetBytes("HVGF-MOCK-NOTO-SANS-GLYPH-TABLE-0123456789");
        var assets = new[]
        {
            new LbcAssetBlob("NotoSans-Regular.hvgf", fontBlob, ContentHash.ComputeSha256(fontBlob)),
        };

        var project = VerdandiCompiler.CompileProject(
            modules,
            entryNamespace: "app",
            linkSingleContainer: true,
            assets: assets);

        Assert.False(project.HasErrors, string.Join("; ", project.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        Assert.Equal(4, project.Modules.Count);
        Assert.Equal("base", project.TopologicalOrder[0]);
        Assert.Equal("app", project.TopologicalOrder[^1]);

        // Verify separate compiled modules carry real ImportTable + RefTarget.ExternalImport links!
        Assert.NotEmpty(project.Modules["left"].Container!.Imports);
        Assert.NotEmpty(project.Modules["right"].Container!.Imports);
        Assert.NotEmpty(project.Modules["app"].Container!.Imports);
        Assert.Contains(
            project.Modules["app"].Container!.Templates.SelectMany(static t => t.Nodes),
            static n => n.Kind == NodeKind.Ref && RefTarget.IsExternal((uint)n.Payload));

        // Verify linked single container: zero remaining imports, deduped identical templates & chunks, DCE removed DeadHelper!
        Assert.NotNull(project.LinkedResult);
        var linked = project.LinkedResult!;
        Assert.False(linked.HasErrors);
        Assert.NotNull(linked.Container);
        Assert.Empty(linked.Container!.Imports);
        Assert.True(linked.Stats.ResolvedImports >= 4);
        Assert.True(linked.Stats.DeduplicatedTemplates >= 1);
        Assert.True(linked.Stats.DeduplicatedChunks >= 1);
        Assert.True(linked.Stats.EliminatedDeadTemplates >= 1);
        Assert.DoesNotContain(linked.Container.Templates, static t => t.Name == "DeadHelper");
        Assert.Contains(linked.Container.ConstantChunks, static c => c.Name == "NotoSans-Regular.hvgf");
        Assert.True(IsaValidator.Validate(linked.Container, new ValidationOptions(VerifyContentHashes: true)).IsSuccess);

        // Verify multi-bundle manifest preserves per-service CodeBundle boundaries for HNBI boot images.
        var manifest = LbcLinker.LinkMultiBundleManifest(
            project.TopologicalOrder.Select(ns => new LbcModuleInput(ns, project.Modules[ns].Container!, project.Modules[ns].ContainerHash)).ToList(),
            assets);
        Assert.False(manifest.HasErrors);
        Assert.Equal(4, manifest.Bundles.Length);
        Assert.Single(manifest.Assets);
        Assert.Equal("NotoSans-Regular.hvgf", manifest.Assets[0].AssetId);
        Assert.NotEqual(ContentHash.Zero, manifest.ManifestHash);
    }

    [Fact]
    public void LbcLinker_Rejects_Missing_Import_Cycles_Hash_Mismatch_And_Conflicting_Exports()
    {
        // 1. Missing import -> LNK001
        const string modWithExtern = """
            extern lasm func MissingOp(x : u64) yields u64 = "@nonexistent_tcb_op"
            func Main yields u64 ret MissingOp(x = 1u64) end
            """;
        var compiled = VerdandiCompiler.Compile(modWithExtern, new CompilerOptions(AllowExternLasm: true));
        Assert.False(compiled.HasErrors);
        var missingRes = LbcLinker.LinkSingleContainer([new LbcModuleInput("m", compiled.Container!)]);
        Assert.True(missingRes.HasErrors);
        Assert.Contains(missingRes.Diagnostics, static d => d.Code == "LNK001");

        // 2. Cyclic module dependency -> LNK002 (via two containers importing each other by alias)
        static NetTemplate MakeRefTemplate(string name, uint importIndex)
        {
            var raw = new NetTemplate(
                Name: name,
                ContentHash: ContentHash.Zero,
                RootPortCount: 2,
                Seam: new SeamMetadata(2, 1, 1, PlacementHint.None),
                Nodes: [NodeDescriptor.Ref(RefTarget.ExternalImport(importIndex), auxCount: 1)],
                Wires:
                [
                    new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                    new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Root(1)),
                ],
                ActivePairs: []);
            return raw with { ContentHash = LbcCodec.ComputeTemplateHash(raw) };
        }

        var modA = new LaeradrContainer(
            LbcFormat.CurrentVersion,
            0,
            [new ImportEntry(ContentHash.Zero, 0, "modB.FuncB")],
            [MakeRefTemplate("FuncA", 0)],
            [],
            0);
        var modB = new LaeradrContainer(
            LbcFormat.CurrentVersion,
            0,
            [new ImportEntry(ContentHash.Zero, 0, "modA.FuncA")],
            [MakeRefTemplate("FuncB", 0)],
            [],
            0);
        var cycleRes = LbcLinker.LinkSingleContainer([
            new LbcModuleInput("modA", modA),
            new LbcModuleInput("modB", modB),
        ]);
        Assert.True(cycleRes.HasErrors);
        Assert.Contains(cycleRes.Diagnostics, static d => d.Code == "LNK002");

        // 3. Container hash mismatch -> LNK004
        var validMod = VerdandiCompiler.Compile("func Main yields i32 ret 1 end");
        var wrongHash = ContentHash.ComputeSha256("not-this-module"u8);
        var hashRes = LbcLinker.LinkSingleContainer([new LbcModuleInput("m", validMod.Container!, ExpectedContainerHash: wrongHash)]);
        Assert.True(hashRes.HasErrors);
        Assert.Contains(hashRes.Diagnostics, static d => d.Code == "LNK004");

        // 4. Conflicting duplicate `@` export -> LNK003
        static NetTemplate MakeConstTemplate(string name, uint immValue)
        {
            var raw = new NetTemplate(
                Name: name,
                ContentHash: ContentHash.Zero,
                RootPortCount: 2,
                Seam: new SeamMetadata(2, 2, 2, PlacementHint.None),
                Nodes: [NodeDescriptor.Era(), NodeDescriptor.ImmU32(immValue)],
                Wires:
                [
                    new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                    new Wire(PortRef.Node(1, PortSlot.Principal), PortRef.Root(1)),
                ],
                ActivePairs: []);
            return raw with { ContentHash = LbcCodec.ComputeTemplateHash(raw) };
        }

        var exp1 = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [MakeConstTemplate("@shared_tcb", 1)], [], 0);
        var exp2 = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [MakeConstTemplate("@shared_tcb", 2)], [], 0);
        var conflictRes = LbcLinker.LinkSingleContainer([
            new LbcModuleInput("e1", exp1),
            new LbcModuleInput("e2", exp2),
        ]);
        Assert.True(conflictRes.HasErrors);
        Assert.Contains(conflictRes.Diagnostics, static d => d.Code == "LNK003");
    }

    [Fact]
    public void CompileProject_Rejects_Cyclic_Namespace_Imports()
    {
        var cyclicProject = VerdandiCompiler.CompileProject([
            new VerdandiSourceModule("a", "import b\nfunc F yields i32 ret b.G() end"),
            new VerdandiSourceModule("b", "import a\nfunc G yields i32 ret a.F() end"),
        ]);

        Assert.True(cyclicProject.HasErrors);
        Assert.Contains(cyclicProject.Diagnostics, static d => d.Code == "LNK002");
    }

    [Fact]
    public void LbcLinker_Enforces_Strict_Sha256_Pinning_And_All_EdgeCase_Diagnostics()
    {
        static NetTemplate MakeConstTemplate(string name, uint immValue)
        {
            var raw = new NetTemplate(
                Name: name,
                ContentHash: ContentHash.Zero,
                RootPortCount: 2,
                Seam: new SeamMetadata(2, 2, 2, PlacementHint.None),
                Nodes: [NodeDescriptor.Era(), NodeDescriptor.ImmU32(immValue)],
                Wires:
                [
                    new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                    new Wire(PortRef.Node(1, PortSlot.Principal), PortRef.Root(1)),
                ],
                ActivePairs: []);
            return raw with { ContentHash = LbcCodec.ComputeTemplateHash(raw) };
        }

        static NetTemplate MakeRefTemplate(string name, uint importIndex)
        {
            var raw = new NetTemplate(
                Name: name,
                ContentHash: ContentHash.Zero,
                RootPortCount: 2,
                Seam: new SeamMetadata(2, 1, 1, PlacementHint.None),
                Nodes: [NodeDescriptor.Ref(RefTarget.ExternalImport(importIndex), auxCount: 1)],
                Wires:
                [
                    new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                    new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Root(1)),
                ],
                ActivePairs: []);
            return raw with { ContentHash = LbcCodec.ComputeTemplateHash(raw) };
        }

        // 1. Strict SHA-256 pinning: tampered dependency hash MUST fail with LNK004 even when alias matches!
        var targetMod = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [MakeConstTemplate("TargetFn", 42)], [], 0);
        var tamperedHash = ContentHash.ComputeSha256("tampered-container"u8);
        var callerPinned = new LaeradrContainer(
            LbcFormat.CurrentVersion,
            0,
            [new ImportEntry(tamperedHash, 0, "dep.TargetFn")],
            [MakeRefTemplate("Main", 0)],
            [],
            0);
        var pinFail = LbcLinker.LinkSingleContainer([
            new LbcModuleInput("dep", targetMod),
            new LbcModuleInput("caller", callerPinned),
        ]);
        Assert.True(pinFail.HasErrors);
        Assert.Contains(pinFail.Diagnostics, static d => d.Code == "LNK004");

        // 2. Empty module list -> LNK001
        var emptyRes = LbcLinker.LinkSingleContainer([]);
        Assert.True(emptyRes.HasErrors);
        Assert.Contains(emptyRes.Diagnostics, static d => d.Code == "LNK001");

        // 3. Self-cycle -> LNK002
        var selfCycle = new LaeradrContainer(
            LbcFormat.CurrentVersion,
            0,
            [new ImportEntry(ContentHash.Zero, 0, "selfMod.SelfFn")],
            [MakeRefTemplate("SelfFn", 0)],
            [],
            0);
        var selfRes = LbcLinker.LinkSingleContainer([new LbcModuleInput("selfMod", selfCycle)]);
        Assert.True(selfRes.HasErrors);
        Assert.Contains(selfRes.Diagnostics, static d => d.Code == "LNK002");

        // 4. Conflicting non-`@` export name across modules -> LNK003
        var c1 = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [MakeConstTemplate("SharedFn", 1)], [], 0);
        var c2 = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [MakeConstTemplate("SharedFn", 2)], [], 0);
        var dupNonAt = LbcLinker.LinkSingleContainer([new LbcModuleInput("m1", c1), new LbcModuleInput("m2", c2)]);
        Assert.True(dupNonAt.HasErrors);
        Assert.Contains(dupNonAt.Diagnostics, static d => d.Code == "LNK003");

        // 5. Asset SHA-256 mismatch -> LNK004
        var validMod = VerdandiCompiler.Compile("func Main yields i32 ret 1 end").Container!;
        var assetFail = LbcLinker.LinkSingleContainer(
            [new LbcModuleInput("m", validMod)],
            [new LbcAssetBlob("font.hvgf", "abc"u8.ToArray(), ContentHash.ComputeSha256("xyz"u8))]);
        Assert.True(assetFail.HasErrors);
        Assert.Contains(assetFail.Diagnostics, static d => d.Code == "LNK004");

        // 6. Missing RootTemplateNames -> LNK006
        var missingRoot = LbcLinker.LinkSingleContainer(
            [new LbcModuleInput("m", validMod)],
            options: new LbcLinkOptions(RootTemplateNames: ["DoesNotExist"]));
        Assert.True(missingRoot.HasErrors);
        Assert.Contains(missingRoot.Diagnostics, static d => d.Code == "LNK006");

        // 7. EntryModuleName with EntryTemplateIndex == null -> LNK006 (must NOT fall through!)
        var noEntryMod = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [MakeConstTemplate("LibFn", 7)], [], EntryTemplateIndex: null);
        var noEntryFail = LbcLinker.LinkSingleContainer(
            [new LbcModuleInput("valid", validMod), new LbcModuleInput("lib", noEntryMod)],
            options: new LbcLinkOptions(EntryModuleName: "lib"));
        Assert.True(noEntryFail.HasErrors);
        Assert.Contains(noEntryFail.Diagnostics, static d => d.Code == "LNK006");

        // 8. Empty ModuleName -> LNK005 diagnostic (no NRE)
        var emptyNameFail = LbcLinker.LinkSingleContainer([new LbcModuleInput(string.Empty, validMod)]);
        Assert.True(emptyNameFail.HasErrors);
        Assert.Contains(emptyNameFail.Diagnostics, static d => d.Code == "LNK005");

        // 9. Manifest hash changes when EntryTemplateIndex changes
        var mWithEntry = LbcLinker.LinkMultiBundleManifest([new LbcModuleInput("m", c1)]);
        var mWithoutEntry = LbcLinker.LinkMultiBundleManifest([new LbcModuleInput("m", c1 with { EntryTemplateIndex = null })]);
        Assert.False(mWithEntry.HasErrors);
        Assert.False(mWithoutEntry.HasErrors);
        Assert.NotEqual(mWithEntry.ManifestHash, mWithoutEntry.ManifestHash);
    }
}
