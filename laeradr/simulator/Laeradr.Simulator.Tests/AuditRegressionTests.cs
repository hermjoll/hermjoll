using System.Collections.Immutable;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Simulator.Tests;

public sealed class AuditRegressionTests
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

    [Fact]
    public void Fix1_NonZeroArityNode_ShippedAcrossProxy_PreservesSubnetsAndAnnihilatesCleanly()
    {
        // Template 0 (tile 0): CON(root.1, ERA) waiting on root.0 (proxy from tile 1)
        var consumerTpl = new NetTemplate(
            "con_consumer",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [NodeDescriptor.Con(), NodeDescriptor.Era()],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Root(1)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Node(1, PortSlot.Principal)),
            ],
            []);

        // Template 1 (tile 1): CON(ImmI32(100), ImmI32(200)) shipped to root.0 (proxy to tile 0)
        var producerTpl = new NetTemplate(
            "con_producer",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.Con(), NodeDescriptor.ImmI32(100), NodeDescriptor.ImmI32(200)],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Node(2, PortSlot.Principal)),
            ],
            []);

        var sim = new ChipSimulator(TileRulesTests.MakeContainer([consumerTpl, producerTpl]), new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        var tile0 = sim.GetTile(0);
        var tile1 = sim.GetTile(1);

        var proxyOn0 = tile0.AllocateProxySlot(new ProxyAddress(1, 0, PortSlot.Principal));
        tile0.LoadTemplateWithRoots(0, [PortValue.FromSlot(proxyOn0, PortSlot.Aux0), PortValue.FromRoot(0)]);

        var proxyOn1 = tile1.AllocateProxySlot(new ProxyAddress(0, (uint)proxyOn0, PortSlot.Aux0));
        tile1.LoadTemplateWithRoots(1, [PortValue.FromSlot(proxyOn1, PortSlot.Principal)]);

        var result = sim.Run();
        Assert.True(result.ReachedNormalForm);
        Assert.Equal(SimValueKind.I32, result.NormalForm.Kind);
        Assert.Equal(100, result.NormalForm.AsI32());
    }

    [Fact]
    public void Fix2_RestoreRegion_CollisionRelocates_PreservesExtendedRefs_And_StolenRegionDeliversRoot()
    {
        // Part A: Collision-safe relocation on RestoreRegion (destination tile already has live slots at 0..2).
        var addTpl = new NetTemplate(
            "add_simple",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(19), NodeDescriptor.OpInt(IntOp.AddChecked), NodeDescriptor.ImmI32(23)],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var sim = new ChipSimulator(TileRulesTests.MakeContainer([addTpl]), new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        var tile0 = sim.GetTile(0);
        var tile1 = sim.GetTile(1);

        // Occupy slots 0..2 on tile 1 with live sentinel values that MUST NOT be overwritten!
        var sentinel0 = tile1.AllocateImmU32Node(0xCAFE_0000);
        var sentinel1 = tile1.AllocateImmU32Node(0xCAFE_0001);
        var sentinel2 = tile1.AllocateImmU32Node(0xCAFE_0002);
        tile1.LinkPorts(PortValue.FromRoot(5), PortValue.FromSlot(sentinel0, PortSlot.Principal));

        // Load add_simple on tile 0 in region 2 (uses slots 0..2), spill, and restore onto tile 1!
        tile0.LoadTemplateWithRoots(0, [PortValue.FromRoot(0)], regionId: 2);
        var image = tile0.SpillRegion(2);
        Assert.NotNull(image);

        tile1.RestoreRegion(image!);
        Assert.Equal(0xCAFE_0000u, tile1.ReadRootValue(5).AsU32());
        Assert.False(tile1.GetSlot(sentinel1).IsFree);
        Assert.False(tile1.GetSlot(sentinel2).IsFree);

        var res = sim.Run();
        Assert.True(res.ReachedNormalForm);
        Assert.Equal(42, tile1.ReadRootValue(0).AsI32());
        Assert.Equal(0xCAFE_0000u, tile1.ReadRootValue(5).AsU32());

        // Part B: Extended REF target survives SpillRegion -> RestoreRegion.
        var extHash = ContentHash.ComputeSha256("ext-spill"u8);
        var extRefTpl = new NetTemplate(
            "ext_ref_spill",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Ref(RefTarget.ExternalImport(0), auxCount: 1),
                NodeDescriptor.ImmI32(1),
                NodeDescriptor.Era(),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Root(0), PortRef.Root(0)),
            ],
            []);
        _ = extRefTpl;

        var cleanExtTpl = new NetTemplate(
            "ext_ref_spill",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Ref(RefTarget.ExternalImport(0), auxCount: 1),
                NodeDescriptor.OpInt(IntOp.AddChecked),
                NodeDescriptor.ImmI32(1),
                NodeDescriptor.Era(),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Root(0)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(3, PortSlot.Principal)),
            ],
            []);

        var extSim = new ChipSimulator(
            TileRulesTests.MakeContainer([cleanExtTpl], imports: [new ImportEntry(extHash, 0, "ext0")]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        extSim.LoadEntry(tileId: 0, regionId: 1);
        var extImg = extSim.GetTile(0).SpillRegion(1);
        Assert.NotNull(extImg);
        Assert.Equal(1, extImg!.ExtendedRefTargets.Length);
        extSim.GetTile(0).RestoreRegion(extImg);
        var extRes = extSim.Run();
        Assert.Equal(ErrCodes.ContractViolation, extRes.NormalForm.AsErrorCode());
    }

    [Fact]
    public void Fix3_OpInt_NarrowWidths_CheckedOverflowAndSaturationClamp()
    {
        // i8
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.AddChecked), NodeDescriptor.ImmI8(127), NodeDescriptor.ImmI8(1)).AsErrorCode());
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.SubChecked), NodeDescriptor.ImmI8(-128), NodeDescriptor.ImmI8(1)).AsErrorCode());
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.MulChecked), NodeDescriptor.ImmI8(20), NodeDescriptor.ImmI8(10)).AsErrorCode());
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.DivChecked), NodeDescriptor.ImmI8(-128), NodeDescriptor.ImmI8(-1)).AsErrorCode());
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.RemChecked), NodeDescriptor.ImmI8(-128), NodeDescriptor.ImmI8(-1)).AsErrorCode());
        Assert.Equal((sbyte)127, RunBinaryOp(NodeDescriptor.OpInt(IntOp.AddSat), NodeDescriptor.ImmI8(100), NodeDescriptor.ImmI8(100)).AsI8());
        Assert.Equal((sbyte)-128, RunBinaryOp(NodeDescriptor.OpInt(IntOp.SubSat), NodeDescriptor.ImmI8(-100), NodeDescriptor.ImmI8(100)).AsI8());

        // i16
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.AddChecked), NodeDescriptor.ImmI16(short.MaxValue), NodeDescriptor.ImmI16(1)).AsErrorCode());
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.DivChecked), NodeDescriptor.ImmI16(short.MinValue), NodeDescriptor.ImmI16(-1)).AsErrorCode());
        Assert.Equal(short.MaxValue, RunBinaryOp(NodeDescriptor.OpInt(IntOp.AddSat), NodeDescriptor.ImmI16(30000), NodeDescriptor.ImmI16(30000)).AsI16());

        // u8
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.UAddChecked), NodeDescriptor.ImmU8(255), NodeDescriptor.ImmU8(1)).AsErrorCode());
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.USubChecked), NodeDescriptor.ImmU8(0), NodeDescriptor.ImmU8(1)).AsErrorCode());
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.UMulChecked), NodeDescriptor.ImmU8(20), NodeDescriptor.ImmU8(20)).AsErrorCode());
        Assert.Equal((byte)255, RunBinaryOp(NodeDescriptor.OpInt(IntOp.UAddSat), NodeDescriptor.ImmU8(200), NodeDescriptor.ImmU8(200)).AsU8());

        // u16
        Assert.Equal(ErrCodes.Overflow, RunBinaryOp(NodeDescriptor.OpInt(IntOp.UAddChecked), NodeDescriptor.ImmU16(ushort.MaxValue), NodeDescriptor.ImmU16(1)).AsErrorCode());
        Assert.Equal(ushort.MaxValue, RunBinaryOp(NodeDescriptor.OpInt(IntOp.UMulSat), NodeDescriptor.ImmU16(1000), NodeDescriptor.ImmU16(1000)).AsU16());
    }

    [Fact]
    public void Fix4_ActorMessageBreakpoint_PreservesMessage_And_FulfillsLaterOnResume()
    {
        var sendTpl = new NetTemplate(
            "send",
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

        var sim = new ChipSimulator(TileRulesTests.MakeContainer([sendTpl]), new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        sim.Breakpoints.AddActorMessage(1);

        var cap = sim.CreateBootCapability(1, targetActorId: 1, CapPermissions.Send);
        var tile1 = sim.GetTile(1);
        var cmd = tile1.AllocateTagNode((uint)ClockCommand.Now);
        var arg = tile1.AllocateImmU32Node(0);
        tile1.LinkPorts(PortValue.FromSlot(cmd, PortSlot.Aux0), PortValue.FromSlot(arg, PortSlot.Principal));
        tile1.LoadTemplateWithRoots(0, [PortValue.FromSlot(cap, PortSlot.Principal), PortValue.FromSlot(cmd, PortSlot.Principal), PortValue.FromRoot(0)]);

        var hit = sim.Run();
        Assert.True(hit.StoppedByBreakpoint);
        Assert.Equal(BreakpointKind.ActorMessage, hit.BreakpointHit!.Value.Kind);

        // Clear breakpoint and resume WITHOUT re-sending: the paused message MUST still be delivered!
        sim.Breakpoints.Clear();
        var resumed = sim.Run();
        Assert.True(resumed.ReachedNormalForm);
        Assert.Equal(1_000UL, sim.ReadRootValue(0, tileId: 1).AsU64());
    }

    [Fact]
    public void Fix5_InFlightSendMsg_ForwardedTransparentlyAfterActorMigrates()
    {
        var sendTpl = new NetTemplate(
            "send_999",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [NodeDescriptor.Send(), NodeDescriptor.ImmU32(999)],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(1)),
            ],
            []);

        var sim = new ChipSimulator(TileRulesTests.MakeContainer([sendTpl]), new SimulatorConfig(MeshWidth: 4, MeshHeight: 4));
        sim.RegisterActor(actorId: 42, hostTileId: 2);
        var cap = sim.CreateBootCapability(0, targetActorId: 42, CapPermissions.Send);
        sim.GetTile(0).LoadTemplateWithRoots(0, [PortValue.FromSlot(cap, PortSlot.Principal), PortValue.FromRoot(0)]);

        // Step tile 0 twice (stage 1 CAP check + stage 2 SEND_MSG enqueue) so the message is in-flight in tile 2's inbox!
        Assert.True(sim.GetTile(0).StepOnce());
        Assert.True(sim.GetTile(0).StepOnce());
        Assert.True(sim.Router.HasPendingForTile(2));

        // Now migrate actor 42 from tile 2 -> tile 11 WHILE the SEND_MSG is already in tile 2's inbox!
        Assert.True(sim.MigrateActor(actorId: 42, targetTileId: 11));

        var res = sim.Run();
        Assert.True(res.ReachedNormalForm);
        Assert.Equal(999UL, res.NormalForm.AsU64());
        Assert.Equal(0UL, res.PerTileCounters[2].ActorMerges);
        Assert.Equal(1UL, res.PerTileCounters[11].ActorMerges);
    }

    [Fact]
    public void Fix6_ReplayPlayer_ReplaysMergeChoiceOrder_And_FailedIoReplies()
    {
        // Part A: Failed IoReply replays as ERR(errorCode), NOT OkScalar(0).
        var sendTpl = new NetTemplate(
            "send",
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

        var simRecord = new ChipSimulator(TileRulesTests.MakeContainer([sendTpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        var capRec = simRecord.CreateBootCapability(0, targetActorId: 1, CapPermissions.Send);
        var t0Rec = simRecord.GetTile(0);
        var badCmd = t0Rec.AllocateTagNode(999); // Invalid Clock command -> EdgeIoResponse.Fail(ContractViolation)
        var badArg = t0Rec.AllocateImmU32Node(0);
        t0Rec.LinkPorts(PortValue.FromSlot(badCmd, PortSlot.Aux0), PortValue.FromSlot(badArg, PortSlot.Principal));
        t0Rec.LoadTemplateWithRoots(0, [PortValue.FromSlot(capRec, PortSlot.Principal), PortValue.FromSlot(badCmd, PortSlot.Principal), PortValue.FromRoot(0)]);

        var recRes = simRecord.Run();
        Assert.Equal(SimValueKind.Err, recRes.NormalForm.Kind);
        Assert.Equal(ErrCodes.ContractViolation, recRes.NormalForm.AsErrorCode());
        Assert.Single(recRes.ReplayLog.IoReplies);
        Assert.False(recRes.ReplayLog.IoReplies[0].Succeeded);
        Assert.Equal(ErrCodes.ContractViolation, recRes.ReplayLog.IoReplies[0].ErrorCode);

        // Replay with a valid Now command: recorded failed IoReply MUST still replay ERR(ContractViolation)!
        var simReplay = new ChipSimulator(
            TileRulesTests.MakeContainer([sendTpl]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ReplayInput: recRes.ReplayLog));
        var capRep = simReplay.CreateBootCapability(0, targetActorId: 1, CapPermissions.Send);
        var t0Rep = simReplay.GetTile(0);
        var goodCmd = t0Rep.AllocateTagNode((uint)ClockCommand.Now);
        var goodArg = t0Rep.AllocateImmU32Node(0);
        t0Rep.LinkPorts(PortValue.FromSlot(goodCmd, PortSlot.Aux0), PortValue.FromSlot(goodArg, PortSlot.Principal));
        t0Rep.LoadTemplateWithRoots(0, [PortValue.FromSlot(capRep, PortSlot.Principal), PortValue.FromSlot(goodCmd, PortSlot.Principal), PortValue.FromRoot(0)]);

        var repRes = simReplay.Run();
        Assert.Equal(SimValueKind.Err, repRes.NormalForm.Kind);
        Assert.Equal(ErrCodes.ContractViolation, repRes.NormalForm.AsErrorCode());

        // Part B: MergeChoice replay buffers out-of-order arrivals and delivers in recorded order!
        var simRecMerge = new ChipSimulator(TileRulesTests.MakeContainer([sendTpl]), new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        simRecMerge.RegisterActor(50, hostTileId: 0);
        simRecMerge.Router.Enqueue(new InterconnectMessage(InterconnectMessageKind.SendMsg, 2, 0, simRecMerge.Router.AllocateSequence())
        {
            TargetActorId = 50,
            SenderActorId = 2,
            CapabilityGeneration = 1,
            Argument = 200,
        });
        simRecMerge.Router.Enqueue(new InterconnectMessage(InterconnectMessageKind.SendMsg, 1, 0, simRecMerge.Router.AllocateSequence())
        {
            TargetActorId = 50,
            SenderActorId = 1,
            CapabilityGeneration = 1,
            Argument = 100,
        });
        var mergeRecRes = simRecMerge.Run();
        Assert.Equal(2, mergeRecRes.ReplayLog.MergeChoices.Length);
        Assert.Equal(2u, mergeRecRes.ReplayLog.MergeChoices[0].SenderId);
        Assert.Equal(1u, mergeRecRes.ReplayLog.MergeChoices[1].SenderId);

        // Now replay with messages arriving in REVERSE order (sender 1 first, then sender 2):
        var simRepMerge = new ChipSimulator(
            TileRulesTests.MakeContainer([sendTpl]),
            new SimulatorConfig(MeshWidth: 2, MeshHeight: 2, ReplayInput: mergeRecRes.ReplayLog));
        simRepMerge.RegisterActor(50, hostTileId: 0);
        simRepMerge.Router.Enqueue(new InterconnectMessage(InterconnectMessageKind.SendMsg, 1, 0, simRepMerge.Router.AllocateSequence())
        {
            TargetActorId = 50,
            SenderActorId = 1,
            CapabilityGeneration = 1,
            Argument = 100,
        });
        simRepMerge.Router.Enqueue(new InterconnectMessage(InterconnectMessageKind.SendMsg, 2, 0, simRepMerge.Router.AllocateSequence())
        {
            TargetActorId = 50,
            SenderActorId = 2,
            CapabilityGeneration = 1,
            Argument = 200,
        });
        var mergeRepRes = simRepMerge.Run();
        Assert.Equal(2, mergeRepRes.ReplayLog.MergeChoices.Length);
        Assert.Equal(2u, mergeRepRes.ReplayLog.MergeChoices[0].SenderId);
        Assert.Equal(1u, mergeRepRes.ReplayLog.MergeChoices[1].SenderId);
    }

    [Fact]
    public void Fix7_DupMeetingCurriedOp_DuplicatesAndEvaluatesBothBranches()
    {
        // OpInt(AddChecked) meets ImmI32(10) -> becomes curried (+10).
        // Its Aux0 is wired to DUP_1(ImmI32(5), ImmI32(32)) -> curried (+10) meets DUP_1!
        // Result on Aux1 is DUP_1(15, 42); annihilating with DUP_1(root.0, root.1) yields 15 and 42!
        var tpl = new NetTemplate(
            "dup_curried_op",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [
                NodeDescriptor.ImmI32(10),
                NodeDescriptor.OpInt(IntOp.AddChecked),
                NodeDescriptor.Dup(1),
                NodeDescriptor.ImmI32(5),
                NodeDescriptor.ImmI32(32),
                NodeDescriptor.Dup(1),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(2, PortSlot.Aux0), PortRef.Node(3, PortSlot.Principal)),
                new Wire(PortRef.Node(2, PortSlot.Aux1), PortRef.Node(4, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Node(5, PortSlot.Principal)),
                new Wire(PortRef.Node(5, PortSlot.Aux0), PortRef.Root(0)),
                new Wire(PortRef.Node(5, PortSlot.Aux1), PortRef.Root(1)),
            ],
            []);

        var sim = new ChipSimulator(TileRulesTests.MakeContainer([tpl]), new SimulatorConfig(MeshWidth: 1, MeshHeight: 1));
        sim.LoadEntry();
        var res = sim.Run();

        Assert.True(res.ReachedNormalForm);
        Assert.Equal(15, sim.ReadRootValue(0).AsI32());
        Assert.Equal(42, sim.ReadRootValue(1).AsI32());
    }

    [Fact]
    public void Fix8_ProcessIncomingMessage_ResetsStaleLastBreakpointHit()
    {
        var addTpl = new NetTemplate(
            "add",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(1), NodeDescriptor.OpInt(IntOp.AddChecked), NodeDescriptor.ImmI32(2)],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        var sim = new ChipSimulator(TileRulesTests.MakeContainer([addTpl]), new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        sim.Breakpoints.AddRule(NodeKind.OpInt, NodeKind.ImmI32);
        sim.LoadEntry(tileId: 0);

        var hit = sim.Run();
        Assert.True(hit.StoppedByBreakpoint);
        Assert.NotNull(sim.GetTile(0).LastBreakpointHit);

        // Now send a StealReq (which returns false when no stealable child region exists):
        // ProcessIncomingMessage MUST reset LastBreakpointHit so ChipSimulator does NOT misreport a stale breakpoint!
        sim.Breakpoints.Clear();
        sim.Router.Enqueue(new InterconnectMessage(InterconnectMessageKind.StealReq, 1, 0, sim.Router.AllocateSequence())
        {
            RequesterTileId = 1,
        });

        var done = sim.Run();
        Assert.True(done.ReachedNormalForm);
        Assert.False(done.StoppedByBreakpoint);
        Assert.Null(sim.GetTile(0).LastBreakpointHit);
        Assert.Equal(3, done.NormalForm.AsI32());
    }

    [Fact]
    public void Fix9_ShippedProxy_PreservesRemoteAddressPayloadHiRaw()
    {
        var emptyTpl = new NetTemplate(
            "const42",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(42)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);

        var sim = new ChipSimulator(TileRulesTests.MakeContainer([emptyTpl]), new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        var tile0 = sim.GetTile(0);
        var tile1 = sim.GetTile(1);

        // Place target value 42 on tile 1 (wired to local proxy stub on tile 1).
        var targetAddr = new ProxyAddress(1, 5, PortSlot.Aux0);
        var recvStubOn0 = tile0.AllocateProxySlot(new ProxyAddress(1, 0, PortSlot.Principal));
        tile0.LinkPorts(PortValue.FromSlot(recvStubOn0, PortSlot.Aux0), PortValue.FromRoot(0));

        // Allocate a real Proxy slot targeting `targetAddr` on tile 1 and ship it into `recvStubOn0` on tile 0!
        var proxySlotOn1 = tile1.AllocateProxySlot(targetAddr);
        var shippedProxy = tile1.GetSlot(proxySlotOn1);

        var interact = new InterconnectMessage(InterconnectMessageKind.Interact, 1, 0, sim.Router.AllocateSequence())
        {
            TargetProxy = new ProxyAddress(0, (uint)recvStubOn0, PortSlot.Aux0),
            ShippedSlot = shippedProxy,
        };

        Assert.True(tile0.ProcessIncomingMessage(interact));
        var receivedPort = tile0.GetRootPort(0);
        Assert.True(receivedPort.IsLocalNode);
        var receivedSlot = tile0.GetSlot(receivedPort.SlotIndex);
        Assert.Equal(NodeKind.Proxy, receivedSlot.Kind);
        Assert.Equal(targetAddr, ProxyAddress.FromTileAndSlotPort(receivedSlot.SubOpOrLabel, (uint)(receivedSlot.Payload64 >> 32)));
    }

    [Fact]
    public void Fix10_CurriedOp_ShippedAcrossProxy_EvaluatesStage2OnDestinationTile()
    {
        // Tile 0: ImmI32(17) <-> OpInt(AddChecked)(Aux0 = proxy to tile 1, Aux1 = root.0).
        // Step 1 curries OpInt(+17) and links its Principal to the Proxy -> ships curried OpInt(+17) to tile 1!
        // Tile 1 holds ImmI32(25) wired to its proxy -> Stage 2 evaluates 17 + 25 = 42 and ships 42 back to tile 0's root.0!
        var curriedSenderTpl = new NetTemplate(
            "curried_sender",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(17), NodeDescriptor.OpInt(IntOp.AddChecked)],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Root(0)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Root(1)),
            ],
            []);

        var operandBTpl = new NetTemplate(
            "operand_b",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(25)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);

        var sim = new ChipSimulator(
            TileRulesTests.MakeContainer([curriedSenderTpl, operandBTpl]),
            new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        var tile0 = sim.GetTile(0);
        var tile1 = sim.GetTile(1);

        var proxyOn1 = tile1.AllocateProxySlot(new ProxyAddress(0, 0, PortSlot.Principal));
        tile1.LoadTemplateWithRoots(1, [PortValue.FromSlot(proxyOn1, PortSlot.Aux0)]);

        var proxyOn0 = tile0.AllocateProxySlot(new ProxyAddress(1, (uint)proxyOn1, PortSlot.Aux0));
        tile0.LoadTemplateWithRoots(0, [PortValue.FromSlot(proxyOn0, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.Run();
        Assert.True(res.ReachedNormalForm);
        Assert.Equal(SimValueKind.I32, res.NormalForm.Kind);
        Assert.Equal(42, res.NormalForm.AsI32());
    }
}
