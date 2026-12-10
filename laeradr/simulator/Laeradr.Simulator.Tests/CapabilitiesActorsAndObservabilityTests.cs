using Laeradr.Isa.Model;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Simulator.Tests;

public sealed class CapabilitiesActorsAndObservabilityTests
{
    private static LaeradrContainer BuildSendTemplateContainer()
    {
        // Template 0: root.0 (CAP) <-> SEND(root.1 = payload, root.2 = reply)
        var sendTpl = new NetTemplate(
            "send_msg",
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

        return TileRulesTests.MakeContainer([sendTpl]);
    }

    [Fact]
    public void Cap_HardwareTagBit_RejectsForgedUntaggedCap()
    {
        // Template with a raw CAP literal loaded WITHOUT AllowPrivilegedBootCaps -> CapTagBit == 0!
        var forgedTpl = new NetTemplate(
            "forged_cap",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.Cap(1, 1, (ushort)CapPermissions.Send),
                NodeDescriptor.Send(),
                NodeDescriptor.ImmU32(0),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Node(2, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux1), PortRef.Root(0)),
            ],
            []);

        // Bypass static validator to verify the HARDWARE CapTagBit defense-in-depth layer directly!
        var sim = new ChipSimulator(
            TileRulesTests.MakeContainer([forgedTpl]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ValidateContainer: false, AllowPrivilegedBootCaps: false));
        sim.LoadEntry();
        var result = sim.Run();

        Assert.True(result.ReachedNormalForm);
        Assert.Equal(SimValueKind.Err, result.NormalForm.Kind);
        Assert.Equal(ErrCodes.ContractViolation, result.NormalForm.AsErrorCode());
    }

    [Fact]
    public void Cap_Attenuate_MonotonicallyNarrows_And_RevocationEmitsErrRevoked()
    {
        var sim = new ChipSimulator(BuildSendTemplateContainer(), new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        var tile0 = sim.GetTile(0);

        // 1. Create boot CAP to built-in Clock actor (ActorId = 1) with Send | Attenuate.
        var bootCap = sim.CreateBootCapability(0, targetActorId: 1, CapPermissions.Send | CapPermissions.Attenuate);
        Assert.True(tile0.GetSlot(bootCap).IsCapabilityTagged);

        // 2. Attenuate to Read only (strips Send!) -> SEND must fail with ERR(ContractViolation).
        var readOnlyCap = tile0.AttenuateCapability(bootCap, CapPermissions.Read);
        Assert.True(tile0.GetSlot(readOnlyCap).IsCapabilityTagged);

        var cmdPayload = tile0.AllocateImmU32Node(0);
        tile0.LoadTemplateWithRoots(
            0,
            [
                PortValue.FromSlot(readOnlyCap, PortSlot.Principal),
                PortValue.FromSlot(cmdPayload, PortSlot.Principal),
                PortValue.FromRoot(0),
            ]);

        var deniedRes = sim.Run();
        Assert.Equal(SimValueKind.Err, deniedRes.NormalForm.Kind);
        Assert.Equal(ErrCodes.ContractViolation, deniedRes.NormalForm.AsErrorCode());

        // 3. Revoke Clock actor capabilities (bumps generation in O(1)) -> bootCap must fail with ERR(Revoked)!
        Assert.True(sim.RevokeActorCapabilities(1));
        var cmdPayload2 = tile0.AllocateImmU32Node(0);
        tile0.LoadTemplateWithRoots(
            0,
            [
                PortValue.FromSlot(bootCap, PortSlot.Principal),
                PortValue.FromSlot(cmdPayload2, PortSlot.Principal),
                PortValue.FromRoot(1),
            ]);

        sim.Run();
        var revokedVal = sim.ReadRootValue(1, tileId: 0);
        Assert.Equal(SimValueKind.Err, revokedVal.Kind);
        Assert.Equal(ErrCodes.Revoked, revokedVal.AsErrorCode());
    }

    [Fact]
    public void ClockEdgeActor_NowAndAfter_ReplyViaUniversalMessaging_And_DeterministicReplayMatchesAcrossMeshSizes()
    {
        // Run on 4x4 mesh sending Clock.Now then Clock.After(250).
        var sim4x4 = new ChipSimulator(BuildSendTemplateContainer(), new SimulatorConfig(MeshWidth: 4, MeshHeight: 4));
        var cap1 = sim4x4.CreateBootCapability(3, targetActorId: 1, CapPermissions.Send);
        var tile3 = sim4x4.GetTile(3);
        var nowCmd = tile3.AllocateTagNode((uint)ClockCommand.Now);
        var nowArg = tile3.AllocateImmU32Node(0);
        tile3.LinkPorts(PortValue.FromSlot(nowCmd, PortSlot.Aux0), PortValue.FromSlot(nowArg, PortSlot.Principal));

        tile3.LoadTemplateWithRoots(
            0,
            [
                PortValue.FromSlot(cap1, PortSlot.Principal),
                PortValue.FromSlot(nowCmd, PortSlot.Principal),
                PortValue.FromRoot(0),
            ]);

        var res4x4 = sim4x4.Run();
        Assert.True(res4x4.ReachedNormalForm);
        var nowVal = sim4x4.ReadRootValue(0, tileId: 3);
        Assert.Equal(SimValueKind.U64, nowVal.Kind);
        Assert.Equal(1_000UL, nowVal.AsU64());
        Assert.Single(res4x4.ReplayLog.IoReplies);

        // Also test Clock.After(250) -> advances ticks by 250!
        var capAfter = sim4x4.CreateBootCapability(3, targetActorId: 1, CapPermissions.Send);
        var afterCmd = tile3.AllocateTagNode((uint)ClockCommand.After);
        var afterArg = tile3.AllocateNum64U64Node(250);
        tile3.LinkPorts(PortValue.FromSlot(afterCmd, PortSlot.Aux0), PortValue.FromSlot(afterArg, PortSlot.Principal));
        tile3.LoadTemplateWithRoots(
            0,
            [
                PortValue.FromSlot(capAfter, PortSlot.Principal),
                PortValue.FromSlot(afterCmd, PortSlot.Principal),
                PortValue.FromRoot(1),
            ]);
        sim4x4.Run();
        Assert.Equal(1_260UL, sim4x4.ReadRootValue(1, tileId: 3).AsU64());

        // Replay on a 1x1 mesh whose live ClockEdgeActor has been advanced to 999_999:
        // Deterministic replay MUST return the recorded 1_000UL from ReplayLog!
        var sim1x1 = new ChipSimulator(
            BuildSendTemplateContainer(),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ReplayInput: res4x4.ReplayLog));
        sim1x1.ClockActor.Advance(999_000);

        var capReplay = sim1x1.CreateBootCapability(0, targetActorId: 1, CapPermissions.Send);
        var tile0 = sim1x1.GetTile(0);
        var replayCmd = tile0.AllocateTagNode((uint)ClockCommand.Now);
        var replayArg = tile0.AllocateImmU32Node(0);
        tile0.LinkPorts(PortValue.FromSlot(replayCmd, PortSlot.Aux0), PortValue.FromSlot(replayArg, PortSlot.Principal));
        tile0.LoadTemplateWithRoots(
            0,
            [
                PortValue.FromSlot(capReplay, PortSlot.Principal),
                PortValue.FromSlot(replayCmd, PortSlot.Principal),
                PortValue.FromRoot(0),
            ]);

        var res1x1 = sim1x1.Run();
        Assert.True(res1x1.ReachedNormalForm);
        Assert.Equal(1_000UL, res1x1.NormalForm.AsU64());
    }

    [Fact]
    public void IntraChipActorMigration_ForwardingTableRoutesSendTransparently()
    {
        // Send a message with a known scalar via a template that supplies ImmU32(777).
        var msgTpl = new NetTemplate(
            "send_777",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [
                NodeDescriptor.Send(),
                NodeDescriptor.ImmU32(777),
            ],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(1)),
            ],
            []);

        var sim2 = new ChipSimulator(TileRulesTests.MakeContainer([msgTpl]), new SimulatorConfig(MeshWidth: 4, MeshHeight: 4));
        sim2.RegisterActor(actorId: 42, hostTileId: 2);
        var cap2 = sim2.CreateBootCapability(0, targetActorId: 42, CapPermissions.Send);
        Assert.True(sim2.MigrateActor(actorId: 42, targetTileId: 11));
        Assert.Equal(1UL, sim2.Actors.TotalMigrations);

        sim2.GetTile(0).LoadTemplateWithRoots(0, [PortValue.FromSlot(cap2, PortSlot.Principal), PortValue.FromRoot(0)]);
        var res = sim2.Run();

        Assert.True(res.ReachedNormalForm);
        Assert.Equal(777UL, res.NormalForm.AsU64());
        Assert.Single(res.ReplayLog.MergeChoices);
        Assert.Equal(42u, res.ReplayLog.MergeChoices[0].ActorId);
        Assert.Equal(1UL, res.PerTileCounters[11].ActorMerges);
    }

    [Fact]
    public void FullTrace_And_Breakpoints_WorkForRulesTemplatesAndActors()
    {
        var incTpl = new NetTemplate(
            "inc",
            ContentHash.Zero,
            RootPortCount: 2,
            SeamMetadata.Default,
            [
                NodeDescriptor.OpInt(IntOp.AddChecked),
                NodeDescriptor.ImmI32(1),
            ],
            [
                new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux0), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(0, PortSlot.Aux1), PortRef.Root(1)),
            ],
            []);

        var entryTpl = new NetTemplate(
            "main",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [
                NodeDescriptor.ImmI32(41),
                NodeDescriptor.Ref(RefTarget.LocalTemplate(1), auxCount: 1),
            ],
            [
                new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Node(1, PortSlot.Principal)),
                new Wire(PortRef.Node(1, PortSlot.Aux0), PortRef.Root(0)),
            ],
            []);

        var sim = new ChipSimulator(
            TileRulesTests.MakeContainer([entryTpl, incTpl]),
            new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, EnableFullTrace: true));
        sim.Breakpoints.AddTemplate("inc");
        sim.LoadEntry();

        // First run halts on template breakpoint "@inc".
        var hit1 = sim.Run();
        Assert.True(hit1.StoppedByBreakpoint);
        Assert.Equal(BreakpointKind.TemplateExpansion, hit1.BreakpointHit!.Value.Kind);
        Assert.Equal("inc", hit1.BreakpointHit.Value.TemplateName);

        // Switch to rule breakpoint (OpInt, ImmI32).
        sim.Breakpoints.Clear();
        sim.Breakpoints.AddRule(NodeKind.OpInt, NodeKind.ImmI32);
        var hit2 = sim.Run();
        Assert.True(hit2.StoppedByBreakpoint);
        Assert.Equal(BreakpointKind.Rule, hit2.BreakpointHit!.Value.Kind);

        // Clear breakpoints and finish to normal form; verify full trace recorded entries!
        sim.Breakpoints.Clear();
        var done = sim.Run();
        Assert.True(done.ReachedNormalForm);
        Assert.Equal(42, done.NormalForm.AsI32());
        Assert.True(done.FullTrace.Length >= 3);
    }

    [Fact]
    public void FaultInjector_FailsIo_DelaysIo_DropsFrames_And_PowersOffTiles()
    {
        var faults = new DeterministicFaultInjector();
        faults.FailIo(edgeTileId: 0, requestSequence: 0, errorCode: ErrCodes.UserBase + 1);

        var sim = new ChipSimulator(
            BuildSendTemplateContainer(),
            new SimulatorConfig(MeshWidth: 2, MeshHeight: 2, FaultInjector: faults));

        var cap = sim.CreateBootCapability(0, targetActorId: 1, CapPermissions.Send);
        var tile0 = sim.GetTile(0);
        var cmd = tile0.AllocateImmU32Node(0);
        tile0.LoadTemplateWithRoots(
            0,
            [
                PortValue.FromSlot(cap, PortSlot.Principal),
                PortValue.FromSlot(cmd, PortSlot.Principal),
                PortValue.FromRoot(0),
            ]);

        var res = sim.Run();
        Assert.True(res.ReachedNormalForm);
        Assert.Equal(SimValueKind.Err, res.NormalForm.Kind);
        Assert.Equal((ushort)(ErrCodes.UserBase + 1), res.NormalForm.AsErrorCode());
        Assert.Equal(1UL, faults.FailedIoCount);

        // Verify tile power-loss & frame drop/reorder hooks.
        faults.PowerOffTileAtStep(tileId: 1, globalStep: 1);
        Assert.True(faults.IsTilePoweredOff(1, 1));
        faults.RestoreTilePower(1);
        Assert.False(faults.IsTilePoweredOff(1, 2));

        faults.DropFrameSequence(10);
        Assert.True(faults.ShouldDropFrame(0, 1, 10));
        faults.ReorderFrameSequence(11);
        Assert.True(faults.ShouldReorderFrame(0, 1, 11));
        faults.DelayIo(0, 5, 3);
        Assert.Equal(3, faults.GetIoDelaySteps(0, 5));
    }

    [Fact]
    public void JulianDate_ExactConversions_CalendarFormatting_AndClockEdgeActorRtcCalibration()
    {
        // 1. Canonical astronomical anchors: J2000.0, Unix Epoch, noon/midnight split, and JDN 0 (-4713-11-24T12:00:00Z).
        Assert.Equal(2_451_545.0, JulianDate.J2000.ToDecimalJulianDate(), precision: 9);
        Assert.Equal(2_440_587.5, JulianDate.UnixEpoch.ToDecimalJulianDate(), precision: 9);
        Assert.Equal(0L, JulianDate.UnixEpoch.ToUnixNanoseconds());
        Assert.Equal(0L, JulianDate.UnixEpoch.ToUnixMilliseconds());
        Assert.Equal(JulianDate.UnixEpoch, JulianDate.FromUnixNanoseconds(0));
        Assert.Equal(JulianDate.UnixEpoch, JulianDate.FromUnixMilliseconds(0));

        var j2000Greg = JulianDate.J2000.ToProlepticGregorianUtc();
        Assert.Equal(new ProlepticGregorianDateTime(2000, 1, 1, 12, 0, 0, 0), j2000Greg);
        Assert.Equal(JulianDate.J2000, JulianDate.FromProlepticGregorianUtc(2000, 1, 1, 12, 0, 0));

        var jdnZero = new JulianDate(0L, 0UL);
        Assert.Equal(new ProlepticGregorianDateTime(-4713, 11, 24, 12, 0, 0, 0), jdnZero.ToProlepticGregorianUtc());
        Assert.Equal(jdnZero, JulianDate.FromProlepticGregorianUtc(-4713, 11, 24, 12, 0, 0));

        // 2. Round-trip across both pre-noon (00:00..11:59) and post-noon (12:00..23:59) UTC + leap years!
        var samples = new[]
        {
            new DateTimeOffset(1969, 12, 31, 23, 59, 59, TimeSpan.Zero),
            new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(1970, 1, 1, 6, 30, 15, TimeSpan.Zero),
            new DateTimeOffset(1970, 1, 1, 12, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2000, 2, 29, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2024, 2, 29, 23, 59, 59, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 10, 22, 33, 27, TimeSpan.Zero),
        };
        foreach (var dto in samples)
        {
            var jd = JulianDate.FromDateTimeOffset(dto);
            Assert.Equal(dto, jd.ToDateTimeOffset());
            var pg = jd.ToProlepticGregorianUtc();
            Assert.Equal(dto.Year, pg.Year);
            Assert.Equal(dto.Month, pg.Month);
            Assert.Equal(dto.Day, pg.Day);
            Assert.Equal(dto.Hour, pg.Hour);
            Assert.Equal(dto.Minute, pg.Minute);
            Assert.Equal(dto.Second, pg.Second);
            Assert.Equal(jd, JulianDate.FromProlepticGregorianUtc(pg.Year, pg.Month, pg.Day, pg.Hour, pg.Minute, pg.Second, pg.Nanosecond));
        }

        // Exact day-boundary nanosecond addition (forward & backward).
        var dec10 = JulianDate.FromProlepticGregorianUtc(2026, 12, 10, 22, 33, 27);
        Assert.Equal(2_461_385L, dec10.JulianDayNumber);
        Assert.Equal("2026-12-10 22:33:27 UTC", CalendarFormatters.Format(dec10, CalendarDisplayKind.ProlepticGregorianUtc));
        Assert.StartsWith("JD 2461385.43989", CalendarFormatters.Format(dec10, CalendarDisplayKind.JulianDateDecimal), StringComparison.Ordinal);
        Assert.Equal("22:33:27Z | JD 2461385.43989", CalendarFormatters.Format(dec10, CalendarDisplayKind.ProlepticGregorianWithJulianDate));

        var plusOneDay = dec10.AddNanoseconds((long)JulianDate.NanosecondsPerDay);
        Assert.Equal(dec10.JulianDayNumber + 1, plusOneDay.JulianDayNumber);
        Assert.Equal(dec10.DayFractionNs, plusOneDay.DayFractionNs);
        Assert.Equal(dec10, plusOneDay.AddNanoseconds(-(long)JulianDate.NanosecondsPerDay));

        // Negative controls: non-leap Feb 29 (1900), Feb 30, Apr 31, NaN decimal JD.
        Assert.Throws<ArgumentOutOfRangeException>(() => JulianDate.FromProlepticGregorianUtc(1900, 2, 29));
        Assert.Throws<ArgumentOutOfRangeException>(() => JulianDate.FromProlepticGregorianUtc(2026, 2, 30));
        Assert.Throws<ArgumentOutOfRangeException>(() => JulianDate.FromProlepticGregorianUtc(2026, 4, 31));
        Assert.Throws<ArgumentOutOfRangeException>(() => JulianDate.FromDecimalJulianDate(double.NaN));

        // 3. ClockEdgeActor GetUtcJulianDate & SetUtcCalibration wire protocol + negative controls!
        var fixedJd = dec10;
        var clock = new ClockEdgeActor(actorId: 1, edgeTileId: 0, utcSource: () => fixedJd, initialStatus: ClockStatus.RtcValid | ClockStatus.HostBacked);
        var getResp = clock.HandleMessage(new EdgeIoRequest(1, 0, 1, 0, (ulong)ClockCommand.GetUtcJulianDate, 0, ReadOnlyMemory<byte>.Empty));
        Assert.True(getResp.Succeeded);
        Assert.True(JulianDateClockReading.TryDecode(getResp.PayloadBytes.Span, out var reading));
        Assert.Equal(fixedJd, reading.UtcJulianDate);
        Assert.True(reading.Status.HasFlag(ClockStatus.RtcValid | ClockStatus.HostBacked));

        // Apply +5 second calibration with +12 ppm slew.
        var calReq = new UtcCalibrationRequest(5_000_000_000L, 12, ClockStatus.RtcValid | ClockStatus.NetworkSynced).Encode();
        var calResp = clock.HandleMessage(new EdgeIoRequest(1, 0, 2, 0, (ulong)ClockCommand.SetUtcCalibration, 0, calReq));
        Assert.True(calResp.Succeeded);
        Assert.True(JulianDateClockReading.TryDecode(calResp.PayloadBytes.Span, out var calReading));
        Assert.Equal(fixedJd.AddNanoseconds(5_000_000_000L), calReading.UtcJulianDate);
        Assert.Equal(12, clock.SlewPpm);
        Assert.True(calReading.Status.HasFlag(ClockStatus.NetworkSynced));

        // Negative controls: out-of-range slew (> 500 ppm) and truncated payload MUST fail closed.
        var badSlew = new UtcCalibrationRequest(0, 999, ClockStatus.RtcValid).Encode();
        var badSlewResp = clock.HandleMessage(new EdgeIoRequest(1, 0, 3, 0, (ulong)ClockCommand.SetUtcCalibration, 0, badSlew));
        Assert.False(badSlewResp.Succeeded);
        Assert.Equal(ErrCodes.ContractViolation, badSlewResp.ErrorCode);

        var shortResp = clock.HandleMessage(new EdgeIoRequest(1, 0, 4, 0, (ulong)ClockCommand.SetUtcCalibration, 0, new byte[4]));
        Assert.False(shortResp.Succeeded);
        Assert.Equal(ErrCodes.ContractViolation, shortResp.ErrorCode);
    }
}
