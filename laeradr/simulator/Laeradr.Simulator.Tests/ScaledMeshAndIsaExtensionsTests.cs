using System.Buffers.Binary;
using System.Collections.Immutable;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Simulator.Tests;

public sealed class ScaledMeshAndIsaExtensionsTests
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

    private static LaeradrContainer BuildBalancedSumTreeContainer(int leafCount)
    {
        var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>();
        var wires = ImmutableArray.CreateBuilder<Wire>();
        var level = new List<PortRef>(leafCount);

        for (var i = 0; i < leafCount; i++)
        {
            var idx = (uint)nodes.Count;
            nodes.Add(NodeDescriptor.ImmI32(i + 1));
            level.Add(PortRef.Node(idx, PortSlot.Principal));
        }

        while (level.Count > 1)
        {
            var next = new List<PortRef>((level.Count + 1) / 2);
            for (var i = 0; i < level.Count; i += 2)
            {
                if (i + 1 >= level.Count)
                {
                    next.Add(level[i]);
                    continue;
                }

                var opIdx = (uint)nodes.Count;
                nodes.Add(NodeDescriptor.OpInt(IntOp.AddChecked));
                wires.Add(new Wire(level[i], PortRef.Node(opIdx, PortSlot.Principal)));
                wires.Add(new Wire(level[i + 1], PortRef.Node(opIdx, PortSlot.Aux0)));
                next.Add(PortRef.Node(opIdx, PortSlot.Aux1));
            }

            level = next;
        }

        wires.Add(new Wire(level[0], PortRef.Root(0)));
        var tpl = new NetTemplate("sum_tree", ContentHash.Zero, 1, SeamMetadata.Default, nodes.ToImmutable(), wires.ToImmutable(), []);
        return TileRulesTests.MakeContainer([tpl]);
    }

    [Fact]
    public void ChipProfiles_MatchNormativeSpecs()
    {
        Assert.Equal(16, ChipProfile.CompactTest.TileCount);
        Assert.Equal(32_768, ChipProfile.CompactTest.SlotsPerTile);
        Assert.Equal(8L * 1024 * 1024, ChipProfile.CompactTest.TotalTileSramBytes);
        Assert.Equal(16 * 1024 * 1024, ChipProfile.CompactTest.ClusterSramCapacityBytes);

        Assert.Equal(64, ChipProfile.DesktopNative.TileCount);
        Assert.Equal(65_536, ChipProfile.DesktopNative.SlotsPerTile);
        Assert.Equal(64L * 1024 * 1024, ChipProfile.DesktopNative.TotalTileSramBytes);
        Assert.Equal(128 * 1024 * 1024, ChipProfile.DesktopNative.ClusterSramCapacityBytes);

        Assert.Equal(256, ChipProfile.HighScale.TileCount);
        Assert.Equal(65_536, ChipProfile.HighScale.SlotsPerTile);
        Assert.Equal(256L * 1024 * 1024, ChipProfile.HighScale.TotalTileSramBytes);
        Assert.Equal(256 * 1024 * 1024, ChipProfile.HighScale.ClusterSramCapacityBytes);

        var desktopCfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative);
        Assert.Equal(8, desktopCfg.MeshWidth);
        Assert.Equal(8, desktopCfg.MeshHeight);
        Assert.Equal(65_536, desktopCfg.SlotsPerTile);
    }

    [Fact]
    public void ParallelBsp_8x8_And_16x16_ProduceBitIdenticalResults_Against_1x1_And_4x4()
    {
        const int leaves = 64;
        var expectedSum = leaves * (leaves + 1) / 2;
        var container = BuildBalancedSumTreeContainer(leaves);

        // 1x1 baseline sequential
        var res1x1 = ChipSimulator.RunContainer(container, new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, SlotsPerTile: 2048));
        Assert.True(res1x1.ReachedNormalForm);
        Assert.Equal(expectedSum, res1x1.NormalForm.AsI32());

        // 4x4, 8x8, and 16x16 parallel BSP across all tiles simultaneously!
        foreach (var (w, h) in new[] { (1, 1), (4, 4), (8, 8), (16, 16) })
        {
            var sim = new ChipSimulator(
                container,
                new SimulatorConfig(
                    MeshWidth: w,
                    MeshHeight: h,
                    SlotsPerTile: 2048,
                    ActiveQueueCapacity: 1024,
                    EnableSpilling: false,
                    ValidateContainer: false));

            for (ushort t = 0; t < sim.TileCount; t++)
            {
                sim.GetTile(t).LoadEntryTemplate(0, regionId: 0);
            }

            var parRes = sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64);
            Assert.True(parRes.ReachedNormalForm);
            Assert.Equal(expectedSum, parRes.NormalForm.AsI32());
            Assert.Equal((ulong)sim.TileCount * res1x1.TotalInteractions, parRes.TotalInteractions);

            for (ushort t = 0; t < sim.TileCount; t++)
            {
                Assert.Equal(expectedSum, sim.ReadRootValue(0, t).AsI32());
            }
        }
    }

    [Fact]
    public void ParallelBsp_CrossTileProxyTree_IsBitIdenticalAcrossWorkerCounts()
    {
        // Build a cross-tile proxy addition tree spanning 4 worker tiles on an 8x8 mesh.
        var leafContainer = BuildBalancedSumTreeContainer(16); // each subtree sums 1..16 = 136
        var add4Tpl = new NetTemplate(
            "add4",
            ContentHash.Zero,
            RootPortCount: 5,
            SeamMetadata.Default,
            [
                NodeDescriptor.OpInt(IntOp.AddChecked),
                NodeDescriptor.OpInt(IntOp.AddChecked),
                NodeDescriptor.OpInt(IntOp.AddChecked),
            ],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                new Wire(PortRef.Root(2), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Root(3), PortRef.Node(1, PortSlot.Aux0)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Node(2, PortSlot.Aux0)),
                new Wire(PortRef.Node(2, PortSlot.Aux1), PortRef.Root(4)),
            ],
            []);
        var multiContainer = TileRulesTests.MakeContainer([leafContainer.Templates[0], add4Tpl]);
        SimValue? baseline = null;

        foreach (var workers in new[] { 1, 2, 4 })
        {
            var sim = new ChipSimulator(
                multiContainer,
                new SimulatorConfig(MeshWidth: 8, MeshHeight: 8, SlotsPerTile: 2048, EnableSpilling: false));

            ushort[] workerTiles = [1, 9, 17, 25];
            var tile0 = sim.GetTile(0);
            var stubs = new PortValue[5];
            for (var i = 0; i < workerTiles.Length; i++)
            {
                var remoteTileId = workerTiles[i];
                var localStub = tile0.AllocateProxySlot(new ProxyAddress(remoteTileId, 0, PortSlot.Principal), 0);
                stubs[i] = PortValue.FromSlot(localStub, PortSlot.Aux0);

                var remoteTile = sim.GetTile(remoteTileId);
                var remoteProxy = remoteTile.AllocateProxySlot(new ProxyAddress(0, (uint)localStub, PortSlot.Aux0), 0);
                remoteTile.LoadTemplateWithRoots(0, [PortValue.FromSlot(remoteProxy, PortSlot.Principal)], regionId: 0);
            }

            stubs[4] = PortValue.FromRoot(0);
            tile0.LoadTemplateWithRoots(1, stubs, regionId: 0);

            var res = sim.RunParallel(maxSteps: 10_000, epochBatchSize: 16, workerCount: workers);
            Assert.True(res.ReachedNormalForm);
            Assert.Equal(136 * 4, res.NormalForm.AsI32());
            if (baseline is null)
            {
                baseline = res.NormalForm;
            }
            else
            {
                Assert.True(baseline.StructurallyEquals(res.NormalForm));
            }
        }
    }

    [Fact]
    public void NewIsaOps_IntConversions_BitOps_And_FltOps_WorkAndFailClosed()
    {
        // IntOp.SignExtend
        Assert.Equal(-5, RunBinaryOp(NodeDescriptor.OpInt(IntOp.SignExtend), NodeDescriptor.ImmI8(-5), NodeDescriptor.ImmU32(32)).AsI32());
        Assert.Equal(-5L, RunBinaryOp(NodeDescriptor.OpInt(IntOp.SignExtend), NodeDescriptor.ImmI8(-5), NodeDescriptor.ImmU32(64)).AsI64());
        Assert.Equal(-300L, RunBinaryOp(NodeDescriptor.OpInt(IntOp.SignExtend), NodeDescriptor.ImmI16(-300), NodeDescriptor.ImmU32(64)).AsI64());
        Assert.Equal(ErrCodes.ContractViolation, RunBinaryOp(NodeDescriptor.OpInt(IntOp.SignExtend), NodeDescriptor.ImmI8(-1), NodeDescriptor.ImmU32(24)).AsErrorCode());

        // IntOp.ZeroExtend
        Assert.Equal(0xFFu, RunBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), NodeDescriptor.ImmI8(-1), NodeDescriptor.ImmU32(32)).AsU32());
        Assert.Equal(0xFFFFUL, RunBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), NodeDescriptor.ImmU16(0xFFFF), NodeDescriptor.ImmU32(64)).AsU64());
        Assert.Equal(0xDEADBEEFUL, RunBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), NodeDescriptor.ImmU32(0xDEADBEEFu), NodeDescriptor.ImmU32(64)).AsU64());

        // IntOp.Truncate
        Assert.Equal((byte)0xEF, RunBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), NodeDescriptor.Num64U64(0x1234_5678_9ABC_DEEFUL), NodeDescriptor.ImmU32(8)).AsU8());
        Assert.Equal((ushort)0xDEEF, RunBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), NodeDescriptor.Num64U64(0x1234_5678_9ABC_DEEFUL), NodeDescriptor.ImmU32(16)).AsU16());
        Assert.Equal(0x9ABC_DEEFu, RunBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), NodeDescriptor.Num64U64(0x1234_5678_9ABC_DEEFUL), NodeDescriptor.ImmU32(32)).AsU32());
        Assert.Equal((sbyte)-1, RunBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), NodeDescriptor.Num64I64(-1L), NodeDescriptor.ImmU32(8)).AsI8());

        // BitOp.Not, Ctz, Bswap, Rotl, Rotr
        Assert.Equal(~0x00FF_00FFu, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Not), NodeDescriptor.ImmU32(0x00FF_00FFu), NodeDescriptor.Era()).AsU32());
        Assert.Equal(~0x0123_4567_89AB_CDEFUL, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Not), NodeDescriptor.Num64U64(0x0123_4567_89AB_CDEFUL), NodeDescriptor.Era()).AsU64());
        Assert.True(RunBinaryOp(NodeDescriptor.OpBit(BitOp.Not), NodeDescriptor.ImmBool(false), NodeDescriptor.Era()).AsBool());
        Assert.Equal(4u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Ctz), NodeDescriptor.ImmU32(0x10u), NodeDescriptor.Era()).AsU32());
        Assert.Equal(64u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Ctz), NodeDescriptor.Num64U64(0UL), NodeDescriptor.Era()).AsU32());
        Assert.Equal(0x7856_3412u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Bswap), NodeDescriptor.ImmU32(0x1234_5678u), NodeDescriptor.Era()).AsU32());
        Assert.Equal(0xEFCD_AB89_6745_2301UL, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Bswap), NodeDescriptor.Num64U64(0x0123_4567_89AB_CDEFUL), NodeDescriptor.Era()).AsU64());
        Assert.Equal(0x0000_0001u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Rotl), NodeDescriptor.ImmU32(0x8000_0000u), NodeDescriptor.ImmU32(1)).AsU32());
        Assert.Equal(0x8000_0000u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Rotr), NodeDescriptor.ImmU32(0x0000_0001u), NodeDescriptor.ImmU32(1)).AsU32());
        Assert.Equal(0x0000_0000_0000_0001UL, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Rotl), NodeDescriptor.Num64U64(0x8000_0000_0000_0000UL), NodeDescriptor.Num64U64(1)).AsU64());
        Assert.Equal(0x8000_0000_0000_0000UL, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Rotr), NodeDescriptor.Num64U64(1UL), NodeDescriptor.Num64U64(1)).AsU64());

        // FltOp.Abs, Floor, Ceil, Min, Max (both f32 and f64)
        Assert.Equal(3.5f, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Abs), NodeDescriptor.ImmF32(-3.5f), NodeDescriptor.Era()).AsF32());
        Assert.Equal(7.25, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Abs), NodeDescriptor.Num64F64(-7.25), NodeDescriptor.Era()).AsF64());
        Assert.Equal(-4.0f, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Floor), NodeDescriptor.ImmF32(-3.1f), NodeDescriptor.Era()).AsF32());
        Assert.Equal(3.0, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Floor), NodeDescriptor.Num64F64(3.9), NodeDescriptor.Era()).AsF64());
        Assert.Equal(-3.0f, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Ceil), NodeDescriptor.ImmF32(-3.9f), NodeDescriptor.Era()).AsF32());
        Assert.Equal(4.0, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Ceil), NodeDescriptor.Num64F64(3.1), NodeDescriptor.Era()).AsF64());
        Assert.Equal(1.25f, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Min), NodeDescriptor.ImmF32(1.25f), NodeDescriptor.ImmF32(9.5f)).AsF32());
        Assert.Equal(9.5, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.Max), NodeDescriptor.Num64F64(1.25), NodeDescriptor.Num64F64(9.5)).AsF64());
    }

    [Fact]
    public void ExtMem_BufferCapBackend_EnforcesBoundsPermissionsRevocationAndZeroAllocSpanOps()
    {
        var backend = new MockBufferCapBackend();
        backend.AddBuffer(bufferId: 7, generation: 1, sizeBytes: 128, CapPermissions.Read | CapPermissions.Write);

        // Template: root.0 = addrDesc, root.1 = valOrArg, root.2 = result
        var extTpl = new NetTemplate(
            "ext_op",
            ContentHash.Zero,
            RootPortCount: 3,
            SeamMetadata.Default,
            [NodeDescriptor.ExtMem(ExtMemOp.StoreU32)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                new Wire(PortRef.Root(2), PortRef.Node(0, PortSlot.Aux1)),
            ],
            []);

        var loadU32Tpl = extTpl with { Name = "load_u32", Nodes = [NodeDescriptor.ExtMem(ExtMemOp.LoadU32)] };
        var storeU8Tpl = extTpl with { Name = "store_u8", Nodes = [NodeDescriptor.ExtMem(ExtMemOp.StoreU8)] };
        var loadU8Tpl = extTpl with { Name = "load_u8", Nodes = [NodeDescriptor.ExtMem(ExtMemOp.LoadU8)] };
        var copyTpl = extTpl with { Name = "copy_range", Nodes = [NodeDescriptor.ExtMem(ExtMemOp.CopyRange)] };
        var zeroTpl = extTpl with { Name = "fill_zero", Nodes = [NodeDescriptor.ExtMem(ExtMemOp.FillZero)] };
        var forgedCapTpl = new NetTemplate(
            "forged_buf_cap",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Cap(7, 1, (ushort)CapPermissions.Write),
                NodeDescriptor.ImmU32(0),
                NodeDescriptor.Con(),
                NodeDescriptor.ExtMem(ExtMemOp.StoreU32),
                NodeDescriptor.ImmU32(1),
            ],
            [
                new Wire(PortRef.Node(2, PortSlot.Aux0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(2, PortSlot.Aux1), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(2, PortSlot.Principal), PortRef.Node(3, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux0), PortRef.Node(4, PortSlot.Principal)),
                new Wire(PortRef.Node(3, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var sim = new ChipSimulator(
            TileRulesTests.MakeContainer([extTpl, loadU32Tpl, storeU8Tpl, loadU8Tpl, copyTpl, zeroTpl, forgedCapTpl]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ValidateContainer: false, AllowPrivilegedBootCaps: false));
        sim.AttachBufferCapBackend(backend);
        var tile = sim.GetTile(0);

        int MakeDesc(uint bufId, uint gen, CapPermissions perms, uint offset)
        {
            var cap = sim.CreateBufferCapability(0, bufId, gen, perms);
            var off = tile.AllocateImmU32Node(offset);
            var pair = tile.AllocateCombNode(0);
            tile.LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux0), PortValue.FromSlot(cap, PortSlot.Principal));
            tile.LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux1), PortValue.FromSlot(off, PortSlot.Principal));
            return pair;
        }

        // 1. StoreU32 0xCAFE_BABE at offset 16 -> LoadU32 back!
        var d1 = MakeDesc(7, 1, CapPermissions.Read | CapPermissions.Write, 16);
        var v1 = tile.AllocateImmU32Node(0xCAFE_BABEu);
        tile.LoadTemplateWithRoots(0, [PortValue.FromSlot(d1, PortSlot.Principal), PortValue.FromSlot(v1, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run().ReachedNormalForm);
        Assert.Equal(0xCAFE_BABEu, BinaryPrimitives.ReadUInt32LittleEndian(backend.GetBytes(7).AsSpan(16, 4)));

        var d2 = MakeDesc(7, 1, CapPermissions.Read, 16);
        var tok = tile.AllocateImmU32Node(0);
        tile.LoadTemplateWithRoots(1, [PortValue.FromSlot(d2, PortSlot.Principal), PortValue.FromSlot(tok, PortSlot.Principal), PortValue.FromRoot(1)]);
        sim.Run();
        var loaded = sim.ReadRootValue(1, 0);
        Assert.Equal(SimValueKind.Comb, loaded.Kind);
        Assert.Equal(0xCAFE_BABEu, loaded.Left!.AsU32());

        // 2. StoreU8 + CopyRange (intra-buffer offset 16 -> offset 40, len 4) + FillZero (offset 16, len 4)
        var dCopy = MakeDesc(7, 1, CapPermissions.Read | CapPermissions.Write, 40);
        var packedSrcLen = tile.AllocateNum64U64Node((16UL << 32) | 4UL);
        tile.LoadTemplateWithRoots(4, [PortValue.FromSlot(dCopy, PortSlot.Principal), PortValue.FromSlot(packedSrcLen, PortSlot.Principal), PortValue.FromRoot(2)]);
        sim.Run();
        Assert.Equal(0xCAFE_BABEu, BinaryPrimitives.ReadUInt32LittleEndian(backend.GetBytes(7).AsSpan(40, 4)));

        var dZero = MakeDesc(7, 1, CapPermissions.Write, 16);
        var zeroLen = tile.AllocateImmU32Node(4);
        tile.LoadTemplateWithRoots(5, [PortValue.FromSlot(dZero, PortSlot.Principal), PortValue.FromSlot(zeroLen, PortSlot.Principal), PortValue.FromRoot(3)]);
        sim.Run();
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(backend.GetBytes(7).AsSpan(16, 4)));

        // 3. Negative controls: Read-only write denied, OOB BufferFault, Forged untagged CAP, Revoked generation!
        var dRo = MakeDesc(7, 1, CapPermissions.Read, 0);
        var vRo = tile.AllocateImmU32Node(1);
        tile.LoadTemplateWithRoots(0, [PortValue.FromSlot(dRo, PortSlot.Principal), PortValue.FromSlot(vRo, PortSlot.Principal), PortValue.FromRoot(4)]);
        sim.Run();
        Assert.Equal((ushort)0x8100, sim.ReadRootValue(4, 0).AsErrorCode()); // PermissionDenied

        var dOob = MakeDesc(7, 1, CapPermissions.Write, 126); // 126 + 4 > 128!
        var vOob = tile.AllocateImmU32Node(1);
        tile.LoadTemplateWithRoots(0, [PortValue.FromSlot(dOob, PortSlot.Principal), PortValue.FromSlot(vOob, PortSlot.Principal), PortValue.FromRoot(5)]);
        sim.Run();
        Assert.Equal((ushort)0x8106, sim.ReadRootValue(5, 0).AsErrorCode()); // BufferFault

        tile.LoadTemplateWithRoots(6, [PortValue.FromRoot(6)]);
        sim.Run();
        Assert.Equal(ErrCodes.ContractViolation, sim.ReadRootValue(6, 0).AsErrorCode());

        backend.Revoke(7);
        var dRevoked = MakeDesc(7, 1, CapPermissions.Read, 0);
        var tokRev = tile.AllocateImmU32Node(0);
        tile.LoadTemplateWithRoots(3, [PortValue.FromSlot(dRevoked, PortSlot.Principal), PortValue.FromSlot(tokRev, PortSlot.Principal), PortValue.FromRoot(7)]);
        sim.Run();
        Assert.Equal(ErrCodes.Revoked, sim.ReadRootValue(7, 0).AsErrorCode());
    }

    [Fact]
    public void MultiBundleResidency_ExternalImportResolution_And_SpawnActorFromBundle_WorkWithoutReset()
    {
        // Bundle B: template 0 (@helper_add10) calls local template 1 (@add5) twice!
        var add5Tpl = new NetTemplate(
            "add5",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [NodeDescriptor.OpInt(IntOp.AddChecked), NodeDescriptor.ImmI32(5)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(1)),
            ],
            []);

        var add10Tpl = new NetTemplate(
            "add10",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [
                NodeDescriptor.Ref(RefTarget.LocalTemplate(1), auxCount: 1),
                NodeDescriptor.Ref(RefTarget.LocalTemplate(1), auxCount: 1),
            ],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Root(1)),
            ],
            []);

        var bundleB = TileRulesTests.MakeContainer([add10Tpl, add5Tpl]);
        var bundleBHash = CodeBundleRegistry.ComputeContainerHash(bundleB);

        // Bundle A (primary): calls ExternalImport(0) -> (bundleBHash, memberIdx: 0) with input 32 -> 42!
        var mainTpl = new NetTemplate(
            "main_ext_call",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.ImmI32(32),
                NodeDescriptor.Ref(RefTarget.ExternalImport(0), auxCount: 1),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Root(0)),
            ],
            []);

        var bundleA = new LaeradrContainer(
            LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            Imports: [new ImportEntry(bundleBHash, MemberIndex: 0, Alias: "add10")],
            Templates: [mainTpl with { ContentHash = Isa.Codec.LbcCodec.ComputeTemplateHash(mainTpl) }],
            ConstantChunks: [],
            EntryTemplateIndex: 0);

        // 1. Without registering bundleB, ExternalImport fails closed with ContractViolation.
        var missingRes = ChipSimulator.RunContainer(bundleA, new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        Assert.True(missingRes.ReachedNormalForm);
        Assert.Equal(ErrCodes.ContractViolation, missingRes.NormalForm.AsErrorCode());

        // 2. Register bundleB dynamically without resetting Tile 0, AND spawn a second actor from bundleB on Tile 2!
        var sim = new ChipSimulator(bundleA, new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        sim.LoadEntry(tileId: 0, regionId: 0);
        sim.RegisterCodeBundle(bundleBHash, bundleB);

        // Spawn a second actor from bundleC on Tile 2 without resetting Tile 0!
        var spawnedTpl = new NetTemplate(
            "spawned_entry",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.ImmI32(100),
                NodeDescriptor.Ref(RefTarget.LocalTemplate(1), auxCount: 1),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Root(0)),
            ],
            []);
        var bundleC = TileRulesTests.MakeContainer([spawnedTpl, add5Tpl]);
        var bundleCHash = sim.RegisterCodeBundle(bundleC);
        var actorId = sim.SpawnActorFromBundle(bundleCHash, entryTemplateIndex: 0, initialTile: 2, regionId: 1);
        Assert.True(sim.Actors.TryGetActor(actorId, out _));

        var res = sim.RunParallel();
        Assert.True(res.ReachedNormalForm);
        Assert.Equal(42, sim.ReadRootValue(0, tileId: 0).AsI32());
        Assert.Equal(105, sim.ReadRootValue(0, tileId: 2).AsI32());
    }

    [Fact]
    public void AutomaticDemandRestore_RestoresSpilledRegionOnIncomingProxyInteract()
    {
        // Tile 0 produces ImmI32(42) and ships it across PROXY to Tile 1 Region 1's AddChecked(10) -> Tile 1 Root 0 (52).
        // Before running, we SPILL Tile 1 Region 1 to ClusterSram (and demote to OffChip!).
        // When Tile 0's INTERACT arrives, Phase B MUST automatically demand-restore Region 1 and produce 52!
        var producerTpl = new NetTemplate(
            "produce_42",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(42)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);

        var consumerTpl = new NetTemplate(
            "add_10",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [NodeDescriptor.OpInt(IntOp.AddChecked), NodeDescriptor.ImmI32(10)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(1)),
            ],
            []);

        var sim = new ChipSimulator(
            TileRulesTests.MakeContainer([producerTpl, consumerTpl]),
            new SimulatorConfig(MeshWidth: 2, MeshHeight: 2, EnableSpilling: false));

        var tile1 = sim.GetTile(1);
        var proxyStubOnTile1 = tile1.AllocateProxySlot(new ProxyAddress(0, 0, PortSlot.Principal), regionId: 1);
        tile1.LoadTemplateWithRoots(
            1,
            [PortValue.FromSlot(proxyStubOnTile1, PortSlot.Aux0), PortValue.FromRoot(0)],
            regionId: 1);

        // Spill Region 1 on Tile 1 to ClusterSram and demote all the way to OffChip!
        Assert.Equal(MemoryTier.ClusterSram, sim.SpillRegionToMemory(tileId: 1, regionId: 1));
        Assert.True(sim.Memory.DemoteClusterRegionToOffChip(tileId: 1, regionId: 1));
        Assert.True(tile1.GetSlot(proxyStubOnTile1).IsFree);

        // Now wire Tile 0's producer to the remote proxy stub on Tile 1!
        var tile0 = sim.GetTile(0);
        var senderProxy = tile0.AllocateProxySlot(new ProxyAddress(1, (uint)proxyStubOnTile1, PortSlot.Aux0), regionId: 0);
        tile0.LoadTemplateWithRoots(0, [PortValue.FromSlot(senderProxy, PortSlot.Principal)], regionId: 0);

        var res = sim.RunParallel(maxSteps: 1000, epochBatchSize: 8);
        Assert.True(res.ReachedNormalForm);
        Assert.Equal(1UL, sim.Memory.TotalDemandRestores);
        Assert.Equal(52, sim.ReadRootValue(0, tileId: 1).AsI32());
    }

    [Fact]
    public void StructuredEdgeTileSend_PreservesFullPayloadAndReplaysDeterministicallyAcrossGrids()
    {
        var sendTpl = new NetTemplate(
            "send_structured",
            ContentHash.Zero,
            RootPortCount: 3,
            SeamMetadata.Default,
            [NodeDescriptor.Send()],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                new Wire(PortRef.Root(2), PortRef.Node(0, PortSlot.Aux1)),
            ],
            []);
        var container = TileRulesTests.MakeContainer([sendTpl]);

        var echoEdge = new StructuredEchoEdgeActor(actorId: 10, edgeTileId: 0);
        var sim8x8 = new ChipSimulator(container, new SimulatorConfig(MeshWidth: 8, MeshHeight: 8));
        sim8x8.RegisterEdgeActor(echoEdge);

        var tile5 = sim8x8.GetTile(5);
        var cap = sim8x8.CreateBootCapability(5, targetActorId: 10, CapPermissions.Send | CapPermissions.Read);

        // Build structured request: CON(cmd=0x42, CON(arg=999, Chunk("HERMJOLL")))
        var cmdNode = tile5.AllocateImmU32Node(0x42);
        var argNode = tile5.AllocateNum64U64Node(999);
        var payloadNode = tile5.AllocateChunkNode("HERMJOLL"u8);
        var inner = tile5.AllocateCombNode(0);
        var outer = tile5.AllocateCombNode(0);
        tile5.LinkPorts(PortValue.FromSlot(inner, PortSlot.Aux0), PortValue.FromSlot(argNode, PortSlot.Principal));
        tile5.LinkPorts(PortValue.FromSlot(inner, PortSlot.Aux1), PortValue.FromSlot(payloadNode, PortSlot.Principal));
        tile5.LinkPorts(PortValue.FromSlot(outer, PortSlot.Aux0), PortValue.FromSlot(cmdNode, PortSlot.Principal));
        tile5.LinkPorts(PortValue.FromSlot(outer, PortSlot.Aux1), PortValue.FromSlot(inner, PortSlot.Principal));

        tile5.LoadTemplateWithRoots(
            0,
            [PortValue.FromSlot(cap, PortSlot.Principal), PortValue.FromSlot(outer, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res8x8 = sim8x8.RunParallel();
        Assert.True(res8x8.ReachedNormalForm);
        var reply = sim8x8.ReadRootValue(0, tileId: 5);
        Assert.Equal(SimValueKind.Comb, reply.Kind);
        Assert.Equal(0u, reply.Left!.AsU32()); // StatusCode == 0 (OK)
        Assert.Equal(0x42_0000_0000UL | 999UL, reply.Right!.Left!.AsU64()); // ScalarResult
        Assert.Equal(SimValueKind.Chunk, reply.Right.Right!.Kind);
        Assert.Equal("ECHO:HERMJOLL"u8.ToArray(), reply.Right.Right.ChunkBytes.AsSpan()[..(int)reply.Right.Right.RawScalar].ToArray());

        // Replay recorded IoReply on a 1x1 mesh with a DIFFERENT edge actor returning garbage -> MUST match 8x8 bit-for-bit!
        var sim1x1 = new ChipSimulator(container, new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ReplayInput: res8x8.ReplayLog));
        sim1x1.RegisterEdgeActor(new StructuredEchoEdgeActor(actorId: 10, edgeTileId: 0, prefix: "WRONG:"));
        var tile0 = sim1x1.GetTile(0);
        var rCap = sim1x1.CreateBootCapability(0, targetActorId: 10, CapPermissions.Send | CapPermissions.Read);
        var rCmd = tile0.AllocateImmU32Node(0x42);
        var rArg = tile0.AllocateNum64U64Node(999);
        var rPay = tile0.AllocateChunkNode("HERMJOLL"u8);
        var rIn = tile0.AllocateCombNode(0);
        var rOut = tile0.AllocateCombNode(0);
        tile0.LinkPorts(PortValue.FromSlot(rIn, PortSlot.Aux0), PortValue.FromSlot(rArg, PortSlot.Principal));
        tile0.LinkPorts(PortValue.FromSlot(rIn, PortSlot.Aux1), PortValue.FromSlot(rPay, PortSlot.Principal));
        tile0.LinkPorts(PortValue.FromSlot(rOut, PortSlot.Aux0), PortValue.FromSlot(rCmd, PortSlot.Principal));
        tile0.LinkPorts(PortValue.FromSlot(rOut, PortSlot.Aux1), PortValue.FromSlot(rIn, PortSlot.Principal));
        tile0.LoadTemplateWithRoots(
            0,
            [PortValue.FromSlot(rCap, PortSlot.Principal), PortValue.FromSlot(rOut, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res1x1 = sim1x1.RunParallel();
        Assert.True(res1x1.ReachedNormalForm);
        Assert.True(reply.StructurallyEquals(res1x1.NormalForm));
    }

    [Fact]
    public void BspWorkerPool_VaryingActiveTileCountsAndWorkerExceptionRecovery_NeverRacesOrDeadlocks()
    {
        // Regression for Audit Finding #1: varying active tile counts across consecutive epochs
        // must never let an idle worker see a stale generation or execute twice.
        var tree = BuildBalancedSumTreeContainer(leafCount: 16);
        var expectedSum = 16 * 17 / 2;
        var sim = new ChipSimulator(tree, new SimulatorConfig(MeshWidth: 8, MeshHeight: 8, SlotsPerTile: 256, EnableSpilling: false));

        int[] activePatterns = [64, 2, 32, 4, 1, 64, 3, 16];
        foreach (var count in activePatterns)
        {
            for (ushort t = 0; t < sim.TileCount; t++)
            {
                sim.GetTile(t).ResetTileGraph();
            }

            for (ushort t = 0; t < count; t++)
            {
                sim.GetTile(t).LoadEntryTemplate(0, regionId: 0);
            }

            var res = sim.RunParallel(maxSteps: 100_000, epochBatchSize: 4);
            Assert.True(res.ReachedNormalForm);
            for (ushort t = 0; t < count; t++)
            {
                Assert.Equal(expectedSum, sim.ReadRootValue(0, tileId: t).AsI32());
            }
        }

        // Exception recovery: force an out-of-slots exception on a background worker tile during Phase A.
        // The pool must synchronize all workers, reset BSP mode, rethrow cleanly, and remain reusable with zero deadlock.
        var bigRefTpl = new NetTemplate(
            "big_expand",
            ContentHash.Zero,
            1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Ref(0),
                NodeDescriptor.ImmI32(1),
                NodeDescriptor.OpInt(IntOp.AddChecked),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Principal), PortRef.Node(2, PortSlot.Aux0)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(2, PortSlot.Aux1)),
                new Wire(PortRef.Node(2, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);
        var overflowContainer = TileRulesTests.MakeContainer([tree.Templates[0], bigRefTpl]);
        var failSim = new ChipSimulator(overflowContainer, new SimulatorConfig(MeshWidth: 4, MeshHeight: 4, SlotsPerTile: 16, ValidateContainer: false, EnableSpilling: false));
        for (ushort t = 0; t < failSim.TileCount; t++)
        {
            failSim.GetTile(t).LoadEntryTemplate(1, regionId: 0);
        }

        Assert.Throws<InvalidOperationException>(() => failSim.StepParallelEpoch(epochBatchSize: 32));

        // Subsequent parallel run on a healthy chip must succeed immediately with zero deadlock!
        var healthy = new ChipSimulator(tree, new SimulatorConfig(MeshWidth: 4, MeshHeight: 4, SlotsPerTile: 256, EnableSpilling: false));
        for (ushort t = 0; t < healthy.TileCount; t++)
        {
            healthy.GetTile(t).LoadEntryTemplate(0, regionId: 0);
        }

        var ok = healthy.RunParallel(maxSteps: 100_000, epochBatchSize: 8);
        Assert.True(ok.ReachedNormalForm);
        Assert.Equal(expectedSum, ok.NormalForm.AsI32());
    }

    [Fact]
    public void ExtMemBufferCap_RejectsForgedPlainChunkAndCopyRangeErrorDoesNotLeakSlots()
    {
        // Regression for Audit Finding #2: untagged Chunk payloads must NEVER be accepted as EXT_MEM BufferCaps,
        // and CopyRange error paths must free/erase source descriptors without leaking slots.
        var backend = new MockBufferCapBackend();
        backend.AddBuffer(bufferId: 7, generation: 1, sizeBytes: 64, CapPermissions.Read | CapPermissions.Write);
        backend.GetBytes(7)[0] = 0xAA;

        var extTpl = new NetTemplate(
            "ext_load_u8",
            ContentHash.Zero,
            3,
            SeamMetadata.Default,
            [NodeDescriptor.ExtMem(ExtMemOp.LoadU8)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(2)),
            ],
            []);
        var copyTpl = new NetTemplate(
            "ext_copy",
            ContentHash.Zero,
            3,
            SeamMetadata.Default,
            [NodeDescriptor.ExtMem(ExtMemOp.CopyRange)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(2)),
            ],
            []);
        var badLenTpl = new NetTemplate(
            "bad_len_f32",
            ContentHash.Zero,
            1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmF32(3.5f)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);
        var sim = new ChipSimulator(TileRulesTests.MakeContainer([extTpl, copyTpl, badLenTpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        sim.AttachBufferCapBackend(backend);
        var tile = sim.GetTile(0);

        // Forge a 36-byte plain Chunk containing bufferId=7, generation=1, perms=Read|Write, offset=0.
        var forged = new byte[36];
        BinaryPrimitives.WriteUInt32LittleEndian(forged.AsSpan(0, 4), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(forged.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(forged.AsSpan(20, 2), (ushort)(CapPermissions.Read | CapPermissions.Write));
        var forgedChunkSlot = tile.AllocateChunkNode(forged);
        var tokSlot = tile.AllocateImmU32Node(0);
        tile.LoadTemplateWithRoots(0, [PortValue.FromSlot(forgedChunkSlot, PortSlot.Principal), PortValue.FromSlot(tokSlot, PortSlot.Principal), PortValue.FromRoot(0)]);
        var loadRes = sim.Run();
        Assert.Equal(SimValueKind.Err, loadRes.NormalForm.Kind);
        Assert.Equal(ErrCodes.ContractViolation, loadRes.NormalForm.AsErrorCode());

        // CopyRange with invalid length (ImmF32) + CON(tagged Cap, offset) source descriptor must not leak srcDescSlot.
        tile.ResetTileGraph();
        var dstCap = sim.CreateBufferCapability(0, 7, 1, CapPermissions.Read | CapPermissions.Write);
        var srcCap = sim.CreateBufferCapability(0, 7, 1, CapPermissions.Read);
        var srcOff = tile.AllocateImmU32Node(0);
        var srcDesc = tile.AllocateCombNode(0);
        tile.LinkPorts(PortValue.FromSlot(srcDesc, PortSlot.Aux0), PortValue.FromSlot(srcCap, PortSlot.Principal));
        tile.LinkPorts(PortValue.FromSlot(srcDesc, PortSlot.Aux1), PortValue.FromSlot(srcOff, PortSlot.Principal));

        var copyArg = tile.AllocateCombNode(0);
        tile.LinkPorts(PortValue.FromSlot(copyArg, PortSlot.Aux0), PortValue.FromSlot(srcDesc, PortSlot.Principal));
        tile.LoadTemplateWithRoots(2, [PortValue.FromSlot(copyArg, PortSlot.Aux1)]);

        tile.LoadTemplateWithRoots(1, [PortValue.FromSlot(dstCap, PortSlot.Principal), PortValue.FromSlot(copyArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        var copyRes = sim.Run();
        Assert.Equal(SimValueKind.Err, copyRes.NormalForm.Kind);
        Assert.Equal(ErrCodes.ContractViolation, copyRes.NormalForm.AsErrorCode());
        Assert.Equal(1, tile.LiveSlotCount); // Only the single ERR node remains at Root(0) — zero leaked slots!
    }

    [Fact]
    public void MultiBundle_UnprivilegedBundleCannotForgeCapsEvenWhenBootBundleIsPrivileged()
    {
        // Regression for Audit Finding #3: AllowPrivilegedBootCaps=true applies ONLY to bundle 0,
        // NEVER to subsequently registered unprivileged bundles!
        var bootTpl = new NetTemplate(
            "boot_noop",
            ContentHash.Zero,
            1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(1)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);
        var forgedBundleTpl = new NetTemplate(
            "unpriv_forge_cap",
            ContentHash.Zero,
            1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Cap(42, 1, (ushort)(CapPermissions.Send | CapPermissions.Read)),
                NodeDescriptor.ImmU32(0x11),
                NodeDescriptor.Send(),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Principal), PortRef.Node(2, PortSlot.Aux0)),
                new Wire(PortRef.Node(2, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var sim = new ChipSimulator(
            TileRulesTests.MakeContainer([bootTpl]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ValidateContainer: false, AllowPrivilegedBootCaps: true));
        var edge = new StructuredEchoEdgeActor(actorId: 42, edgeTileId: 0);
        sim.RegisterEdgeActor(edge);

        var unprivBundle = TileRulesTests.MakeContainer([forgedBundleTpl]);
        var bundleId = sim.RegisterCodeBundle(ContentHash.ComputeSha256("unpriv-bundle"u8), unprivBundle, allowPrivilegedCaps: false);
        sim.GetTile(0).LoadBundleTemplate(bundleId, 0, [PortValue.FromRoot(0)], regionId: 0);

        var res = sim.Run();
        Assert.Equal(SimValueKind.Err, res.NormalForm.Kind);
        Assert.Equal(ErrCodes.ContractViolation, res.NormalForm.AsErrorCode());
        Assert.Equal(0, edge.CallCount);
    }

    [Fact]
    public void MultiEdgeActors_SharingEdgeTileZero_ReplayWithoutKeyCollision()
    {
        // Regression for Audit Findings #6 and #7: two edge actors sharing EdgeTileId=0
        // must allocate distinct replay sequences so IoReply keys never collide.
        var sendTpl = new NetTemplate(
            "send_two_edges",
            ContentHash.Zero,
            3,
            SeamMetadata.Default,
            [NodeDescriptor.Send()],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Root(1), PortRef.Node(0, PortSlot.Aux0)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(2)),
            ],
            []);
        var container = TileRulesTests.MakeContainer([sendTpl]);

        var sim8 = new ChipSimulator(container, new SimulatorConfig(MeshWidth: 4, MeshHeight: 4));
        sim8.RegisterEdgeActor(new StructuredEchoEdgeActor(actorId: 10, edgeTileId: 0, prefix: "A:"));
        sim8.RegisterEdgeActor(new StructuredEchoEdgeActor(actorId: 11, edgeTileId: 0, prefix: "B:"));

        static void EnqueueEdgeSend(ChipSimulator sim, ushort tileId, uint edgeId, ReadOnlySpan<byte> payload)
        {
            var tile = sim.GetTile(tileId);
            var cap = sim.CreateBootCapability(tileId, edgeId, CapPermissions.Send | CapPermissions.Read);
            var cmd = tile.AllocateImmU32Node(edgeId);
            var arg = tile.AllocateNum64U64Node(edgeId * 10);
            var chunk = tile.AllocateChunkNode(payload);
            var inner = tile.AllocateCombNode(0);
            var outer = tile.AllocateCombNode(0);
            tile.LinkPorts(PortValue.FromSlot(inner, PortSlot.Aux0), PortValue.FromSlot(arg, PortSlot.Principal));
            tile.LinkPorts(PortValue.FromSlot(inner, PortSlot.Aux1), PortValue.FromSlot(chunk, PortSlot.Principal));
            tile.LinkPorts(PortValue.FromSlot(outer, PortSlot.Aux0), PortValue.FromSlot(cmd, PortSlot.Principal));
            tile.LinkPorts(PortValue.FromSlot(outer, PortSlot.Aux1), PortValue.FromSlot(inner, PortSlot.Principal));
            tile.LoadTemplateWithRoots(0, [PortValue.FromSlot(cap, PortSlot.Principal), PortValue.FromSlot(outer, PortSlot.Principal), PortValue.FromRoot(0)]);
        }

        EnqueueEdgeSend(sim8, tileId: 1, edgeId: 10, "ONE"u8);
        EnqueueEdgeSend(sim8, tileId: 2, edgeId: 11, "TWO"u8);

        var rec = sim8.RunParallel();
        Assert.True(rec.ReachedNormalForm);
        var replyA = sim8.ReadRootValue(0, tileId: 1);
        var replyB = sim8.ReadRootValue(0, tileId: 2);
        Assert.Equal("A:ONE"u8.ToArray(), replyA.Right!.Right!.ChunkBytes.AsSpan()[..(int)replyA.Right.Right.RawScalar].ToArray());
        Assert.Equal("B:TWO"u8.ToArray(), replyB.Right!.Right!.ChunkBytes.AsSpan()[..(int)replyB.Right.Right.RawScalar].ToArray());
        Assert.Equal(2, rec.ReplayLog.IoReplies.Length);
        Assert.NotEqual(rec.ReplayLog.IoReplies[0].RequestSequence, rec.ReplayLog.IoReplies[1].RequestSequence);

        // Replay with deliberately WRONG live actors -> must reproduce A:ONE and B:TWO bit-for-bit!
        var simReplay = new ChipSimulator(container, new SimulatorConfig(MeshWidth: 4, MeshHeight: 4, ReplayInput: rec.ReplayLog));
        simReplay.RegisterEdgeActor(new StructuredEchoEdgeActor(actorId: 10, edgeTileId: 0, prefix: "WRONG_A:"));
        simReplay.RegisterEdgeActor(new StructuredEchoEdgeActor(actorId: 11, edgeTileId: 0, prefix: "WRONG_B:"));
        EnqueueEdgeSend(simReplay, tileId: 1, edgeId: 10, "ONE"u8);
        EnqueueEdgeSend(simReplay, tileId: 2, edgeId: 11, "TWO"u8);

        var rep = simReplay.RunParallel();
        Assert.True(rep.ReachedNormalForm);
        Assert.True(replyA.StructurallyEquals(simReplay.ReadRootValue(0, tileId: 1)));
        Assert.True(replyB.StructurallyEquals(simReplay.ReadRootValue(0, tileId: 2)));
    }

    [Fact]
    public void CoordinatorLockedIsaContract_WrapConversionsBitwiseWidthAndFloatSaturation()
    {
        // Regression for Audit Finding #8: exact coordinator-locked ISA contract matching Verdandi compiler!

        // 1. Wrapping arithmetic preserves exact operand NodeKind and wraps at exact bit width.
        var u8Add = RunBinaryOp(NodeDescriptor.OpInt(IntOp.AddWrap), NodeDescriptor.ImmU8(250), NodeDescriptor.ImmU8(10));
        Assert.Equal(SimValueKind.U8, u8Add.Kind);
        Assert.Equal((byte)4, u8Add.AsU8());

        var u8Sub = RunBinaryOp(NodeDescriptor.OpInt(IntOp.SubWrap), NodeDescriptor.ImmU8(4), NodeDescriptor.ImmU8(10));
        Assert.Equal(SimValueKind.U8, u8Sub.Kind);
        Assert.Equal((byte)250, u8Sub.AsU8());

        var i8Add = RunBinaryOp(NodeDescriptor.OpInt(IntOp.AddWrap), NodeDescriptor.ImmI8(120), NodeDescriptor.ImmI8(20));
        Assert.Equal(SimValueKind.I8, i8Add.Kind);
        Assert.Equal((sbyte)-116, i8Add.AsI8());

        var u16Mul = RunBinaryOp(NodeDescriptor.OpInt(IntOp.MulWrap), NodeDescriptor.ImmU16(300), NodeDescriptor.ImmU16(300));
        Assert.Equal(SimValueKind.U16, u16Mul.Kind);
        Assert.Equal(unchecked((ushort)(300 * 300)), u16Mul.AsU16());

        var u64Add = RunBinaryOp(NodeDescriptor.OpInt(IntOp.AddWrap), NodeDescriptor.Num64U64(ulong.MaxValue), NodeDescriptor.Num64U64(2));
        Assert.Equal(SimValueKind.U64, u64Add.Kind);
        Assert.Equal(1UL, u64Add.AsU64());

        var u64Sub = RunBinaryOp(NodeDescriptor.OpInt(IntOp.SubWrap), NodeDescriptor.Num64U64(0), NodeDescriptor.Num64U64(1));
        Assert.Equal(SimValueKind.U64, u64Sub.Kind);
        Assert.Equal(ulong.MaxValue, u64Sub.AsU64());

        // 2. Integer conversions with plain, 0x80|width (unsigned target), and 0x100|width (signed target).
        var sextToU64 = RunBinaryOp(NodeDescriptor.OpInt(IntOp.SignExtend), NodeDescriptor.ImmI32(-1), NodeDescriptor.ImmU32(0x80 | 64));
        Assert.Equal(SimValueKind.U64, sextToU64.Kind);
        Assert.Equal(0xFFFF_FFFF_FFFF_FFFFUL, sextToU64.AsU64());

        var zextToI32 = RunBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), NodeDescriptor.ImmU8(200), NodeDescriptor.ImmU32(0x100 | 32));
        Assert.Equal(SimValueKind.I32, zextToI32.Kind);
        Assert.Equal(200, zextToI32.AsI32());

        var truncToU8 = RunBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), NodeDescriptor.ImmI32(-1), NodeDescriptor.ImmU32(0x80 | 8));
        Assert.Equal(SimValueKind.U8, truncToU8.Kind);
        Assert.Equal((byte)255, truncToU8.AsU8());

        var truncToI8 = RunBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), NodeDescriptor.ImmU32(255), NodeDescriptor.ImmU32(0x100 | 8));
        Assert.Equal(SimValueKind.I8, truncToI8.Kind);
        Assert.Equal((sbyte)-1, truncToI8.AsI8());

        var badTarget = RunBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), NodeDescriptor.ImmU32(1), NodeDescriptor.ImmU32(0x180 | 8));
        Assert.Equal(SimValueKind.Err, badTarget.Kind);
        Assert.Equal(ErrCodes.ContractViolation, badTarget.AsErrorCode());

        // 3. Bitwise ops strictly follow operand a's width and exact NodeKind (never promoted by b).
        var i8Sar = RunBinaryOp(NodeDescriptor.OpBit(BitOp.Sar), NodeDescriptor.ImmI8(-2), NodeDescriptor.Num64U64(1));
        Assert.Equal(SimValueKind.I8, i8Sar.Kind);
        Assert.Equal((sbyte)-1, i8Sar.AsI8());

        var u8Rotl = RunBinaryOp(NodeDescriptor.OpBit(BitOp.Rotl), NodeDescriptor.ImmU8(0x81), NodeDescriptor.Num64U64(1));
        Assert.Equal(SimValueKind.U8, u8Rotl.Kind);
        Assert.Equal((byte)0x03, u8Rotl.AsU8());

        var u16Rotr = RunBinaryOp(NodeDescriptor.OpBit(BitOp.Rotr), NodeDescriptor.ImmU16(0x8001), NodeDescriptor.Num64U64(1));
        Assert.Equal(SimValueKind.U16, u16Rotr.Kind);
        Assert.Equal((ushort)0xC000, u16Rotr.AsU16());

        var u32ShlByU64 = RunBinaryOp(NodeDescriptor.OpBit(BitOp.Shl), NodeDescriptor.ImmU32(1), NodeDescriptor.Num64U64(4));
        Assert.Equal(SimValueKind.U32, u32ShlByU64.Kind);
        Assert.Equal(16u, u32ShlByU64.AsU32());

        var i32Sar = RunBinaryOp(NodeDescriptor.OpBit(BitOp.Sar), NodeDescriptor.ImmI32(-16), NodeDescriptor.ImmU32(2));
        Assert.Equal(SimValueKind.I32, i32Sar.Kind);
        Assert.Equal(-4, i32Sar.AsI32());

        Assert.Equal(7u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Clz), NodeDescriptor.ImmU8(1), NodeDescriptor.Era()).AsU32());
        Assert.Equal(8u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Clz), NodeDescriptor.ImmU8(0), NodeDescriptor.Era()).AsU32());
        Assert.Equal(8u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Ctz), NodeDescriptor.ImmU8(0), NodeDescriptor.Era()).AsU32());
        Assert.Equal(15u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Clz), NodeDescriptor.ImmU16(1), NodeDescriptor.Era()).AsU32());
        Assert.Equal(16u, RunBinaryOp(NodeDescriptor.OpBit(BitOp.Ctz), NodeDescriptor.ImmU16(0), NodeDescriptor.Era()).AsU32());

        // 4. Deterministic FltOp.ToInt / ToUInt saturation (identical on x86-64 and ARM64).
        Assert.Equal(0L, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToInt), NodeDescriptor.Num64F64(double.NaN), NodeDescriptor.Era()).AsI64());
        Assert.Equal(long.MaxValue, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToInt), NodeDescriptor.Num64F64(double.PositiveInfinity), NodeDescriptor.Era()).AsI64());
        Assert.Equal(long.MinValue, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToInt), NodeDescriptor.Num64F64(double.NegativeInfinity), NodeDescriptor.Era()).AsI64());
        Assert.Equal(long.MaxValue, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToInt), NodeDescriptor.Num64F64(1e30), NodeDescriptor.Era()).AsI64());
        Assert.Equal(long.MinValue, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToInt), NodeDescriptor.Num64F64(-1e30), NodeDescriptor.Era()).AsI64());

        Assert.Equal(0UL, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToUInt), NodeDescriptor.Num64F64(double.NaN), NodeDescriptor.Era()).AsU64());
        Assert.Equal(0UL, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToUInt), NodeDescriptor.Num64F64(-5.0), NodeDescriptor.Era()).AsU64());
        Assert.Equal(0UL, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToUInt), NodeDescriptor.Num64F64(double.NegativeInfinity), NodeDescriptor.Era()).AsU64());
        Assert.Equal(ulong.MaxValue, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToUInt), NodeDescriptor.Num64F64(double.PositiveInfinity), NodeDescriptor.Era()).AsU64());
        Assert.Equal(ulong.MaxValue, RunBinaryOp(NodeDescriptor.OpFlt(FltOp.ToUInt), NodeDescriptor.Num64F64(1e30), NodeDescriptor.Era()).AsU64());
    }

    [Fact]
    public void DemandRestore_FullTileEvictionAndSlotRelocation_RemapsIncomingFrameCleanly()
    {
        // Regression for Audit Finding #10: when a spilled region's original slot indices are reused
        // by newer regions AND the tile is full, demand-restore evicts via bounded loop, relocates slots,
        // and remaps the incoming INTERACT frame cleanly without dropping or corrupting slots.
        var recvTpl = new NetTemplate(
            "recv_add_100",
            ContentHash.Zero,
            2,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(100), NodeDescriptor.OpInt(IntOp.AddChecked)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Aux0)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Root(1)),
            ],
            []);
        var sendValTpl = new NetTemplate(
            "send_23",
            ContentHash.Zero,
            1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(23)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);
        var fillerTpl = new NetTemplate(
            "filler_region",
            ContentHash.Zero,
            1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(1), NodeDescriptor.ImmI32(2), NodeDescriptor.Con()],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(2, PortSlot.Aux0)),
                new Wire(PortRef.Node(1, PortSlot.Principal), PortRef.Node(2, PortSlot.Aux1)),
                new Wire(PortRef.Node(2, PortSlot.Principal), PortRef.Root(0)),
            ],
            []);

        var container = TileRulesTests.MakeContainer([recvTpl, sendValTpl, fillerTpl]);
        var sim = new ChipSimulator(
            container,
            new SimulatorConfig(MeshWidth: 2, MeshHeight: 1, SlotsPerTile: 16, EnableSpilling: true));

        var tile0 = sim.GetTile(0);
        var tile1 = sim.GetTile(1);

        // Place receiver in region 1 on tile 1 (occupies slots 0, 1, 2) and spill region 1!
        var proxyStubOnTile1 = tile1.AllocateProxySlot(new ProxyAddress(0, 0, PortSlot.Principal), regionId: 1);
        tile1.LoadTemplateWithRoots(0, [PortValue.FromSlot(proxyStubOnTile1, PortSlot.Aux0), PortValue.FromRoot(0)], regionId: 1);
        Assert.Equal(MemoryTier.ClusterSram, sim.SpillRegionToMemory(tileId: 1, regionId: 1));

        // Now fill tile 1 almost completely with regions 2..6 reusing slots 0..14 (causing BOTH slot collision AND full-tile eviction on restore!).
        for (byte r = 2; r <= 6; r++)
        {
            tile1.LoadTemplateWithRoots(2, [PortValue.FromRoot(r)], regionId: r);
        }

        Assert.True(tile1.LiveSlotCount >= 14);

        // Wire tile 0 to ship ImmI32(23) to region 1's original spilled proxy slot!
        var senderProxy = tile0.AllocateProxySlot(new ProxyAddress(1, (uint)proxyStubOnTile1, PortSlot.Aux0), regionId: 0);
        tile0.LoadTemplateWithRoots(1, [PortValue.FromSlot(senderProxy, PortSlot.Principal)], regionId: 0);

        var res = sim.RunParallel(maxSteps: 10_000, epochBatchSize: 8);
        Assert.True(res.ReachedNormalForm);
        Assert.True(sim.Memory.TotalDemandRestores >= 1);
        Assert.Equal(123, sim.ReadRootValue(0, tileId: 1).AsI32());
    }

    private sealed class MockBufferCapBackend : IBufferCapMemoryBackend
    {
        private readonly Dictionary<uint, (uint Gen, byte[] Data, CapPermissions Perms, bool Freed)> _bufs = [];

        public void AddBuffer(uint bufferId, uint generation, int sizeBytes, CapPermissions perms) =>
            _bufs[bufferId] = (generation, new byte[sizeBytes], perms, false);

        public byte[] GetBytes(uint bufferId) => _bufs[bufferId].Data;

        public void Revoke(uint bufferId)
        {
            var e = _bufs[bufferId];
            _bufs[bufferId] = (e.Gen + 1, e.Data, e.Perms, true);
        }

        public bool TryAccessComputeBuffer(
            uint bufferId,
            uint generation,
            CapPermissions callerPermissions,
            bool requireWrite,
            int byteOffset,
            int byteLength,
            out Span<byte> slice,
            out ushort errorCode)
        {
            slice = default;
            if (!_bufs.TryGetValue(bufferId, out var entry) || entry.Freed || entry.Gen != generation)
            {
                errorCode = ErrCodes.Revoked;
                return false;
            }

            var req = requireWrite ? CapPermissions.Write : CapPermissions.Read;
            if ((callerPermissions & req) == 0 || (entry.Perms & req) == 0)
            {
                errorCode = 0x8100;
                return false;
            }

            if (byteOffset < 0 || byteLength < 0 || (long)byteOffset + byteLength > entry.Data.Length)
            {
                errorCode = 0x8106;
                return false;
            }

            slice = entry.Data.AsSpan(byteOffset, byteLength);
            errorCode = 0;
            return true;
        }
    }

    private sealed class StructuredEchoEdgeActor(uint actorId, ushort edgeTileId, string prefix = "ECHO:") : IEdgeTileActor
    {
        private int _callCount;

        public uint ActorId { get; } = actorId;

        public ushort EdgeTileId { get; } = edgeTileId;

        public string Name => "StructuredEcho";

        public int CallCount => Volatile.Read(ref _callCount);

        public EdgeIoResponse HandleMessage(EdgeIoRequest request)
        {
            Interlocked.Increment(ref _callCount);
            var pfx = System.Text.Encoding.UTF8.GetBytes(prefix);
            var combined = new byte[pfx.Length + request.Payload.Length];
            pfx.CopyTo(combined, 0);
            request.Payload.Span.CopyTo(combined.AsSpan(pfx.Length));
            return EdgeIoResponse.OkScalar((request.CommandOrTag << 32) | request.Argument, combined);
        }
    }
}
