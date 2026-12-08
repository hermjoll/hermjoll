using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Microkernel.Tests;

public sealed class CompartmentIsolationAndSchedulerTests
{
    private const string ProgramV1 = """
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

    private const string ProgramV2 = """
        func Mul
            a : i32
            b : i32
        yields i32
            ret a * b
        end

        func Main yields i32
            ret Mul(a = 7, b = 12)
        end
        """;

    [Fact]
    public void BudgetSlice_40Byte_Binary_RoundTrip_And_Validation()
    {
        var slice = new BudgetSlice(
            StepsPerEpoch: 8192,
            MaxNodeSlots: 4096,
            MaxBufferBytes: 1_048_576,
            MaxActors: 16,
            MaxMailboxMsgs: 64,
            PriorityClass: PriorityClass.Interactive,
            TilePlacement: TilePlacement.TileMask,
            TileMask: 0b0101UL);

        var bytes = slice.ToBytes();
        Assert.Equal(BudgetSlice.ByteSize, bytes.Length);
        Assert.True(BudgetSlice.TryReadFrom(bytes, out var decoded, out var err));
        Assert.Equal(KernelErrorCodes.None, err);
        Assert.Equal(slice, decoded);

        // Reserved != 0, invalid priority, invalid placement, truncated -> InvalidBudget.
        Assert.False(BudgetSlice.TryReadFrom(bytes.AsSpan(0, 20), out _, out var truncErr));
        Assert.Equal(KernelErrorCodes.InvalidBudget, truncErr);

        var badPrio = (byte[])bytes.Clone();
        badPrio[28] = 9;
        Assert.False(BudgetSlice.TryReadFrom(badPrio, out _, out _));

        var badReserved = (byte[])bytes.Clone();
        badReserved[30] = 1;
        Assert.False(BudgetSlice.TryReadFrom(badReserved, out _, out _));
    }

    [Fact]
    public void Strict_Hierarchical_Budget_Conservation_And_Monotonic_Attenuation()
    {
        var store = new InMemoryContentStore();
        var (codeHash, entryIdx, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, ProgramV1);
        var rootBudget = new BudgetSlice(50_000, 10_000, 10 * 1024 * 1024, 100, 32, PriorityClass.RealtimeUi, TilePlacement.AutoSpread, TileMask: 0);
        var mgr = new CompartmentManager(rootBudget, store, chipTileCount: 8);

        // Spawn Interactive parent restricted to tiles 0..3 (mask 0x0F).
        var parentBudget = new BudgetSlice(20_000, 4_000, 4 * 1024 * 1024, 20, 16, PriorityClass.Interactive, TilePlacement.TileMask, TileMask: 0x0FUL);
        var pRes = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, parentBudget, RestartPolicy.OneForOne, [], "Parent"));
        Assert.True(pRes.Succeeded);
        Assert.True(mgr.RootCompartment.Budget.CheckConservation());
        Assert.Equal(30_000UL, mgr.RootCompartment.Budget.Available.StepsPerEpoch);

        // Negative control 1: Interactive parent CANNOT spawn a RealtimeUi child -> ERR(InvalidBudget).
        var illegalPrio = new BudgetSlice(2_000, 500, 65536, 4, 8, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);
        var prioFail = mgr.SpawnCompartment(new SpawnRequest(pRes.Value!.CompartmentId, codeHash, 0, illegalPrio, RestartPolicy.TerminateSilent, [], "TooHighPrio"));
        Assert.False(prioFail.Succeeded);
        Assert.Equal(KernelErrorCodes.InvalidBudget, prioFail.ErrorCode);

        // Negative control 2: Child CANNOT widen tile_mask outside parent's 0x0F -> ERR(InvalidBudget).
        var illegalMask = new BudgetSlice(2_000, 500, 65536, 4, 8, PriorityClass.Background, TilePlacement.TileMask, TileMask: 0x30UL);
        var maskFail = mgr.SpawnCompartment(new SpawnRequest(pRes.Value.CompartmentId, codeHash, 0, illegalMask, RestartPolicy.TerminateSilent, [], "WideMask"));
        Assert.False(maskFail.Succeeded);
        Assert.Equal(KernelErrorCodes.InvalidBudget, maskFail.ErrorCode);

        // Negative control 3: Child requesting > parent available buffer bytes -> ERR(QuotaExceeded).
        var tooBig = new BudgetSlice(2_000, 500, 5 * 1024 * 1024, 4, 8, PriorityClass.Background, TilePlacement.AutoSpread);
        var quotaFail = mgr.SpawnCompartment(new SpawnRequest(pRes.Value.CompartmentId, codeHash, 0, tooBig, RestartPolicy.TerminateSilent, [], "TooBig"));
        Assert.False(quotaFail.Succeeded);
        Assert.Equal(KernelErrorCodes.QuotaExceeded, quotaFail.ErrorCode);

        // Valid child + grandchild spawn.
        var childBudget = new BudgetSlice(8_000, 1_500, 1 * 1024 * 1024, 8, 8, PriorityClass.Background, TilePlacement.PinTile, TileMask: 0x04UL);
        var cRes = mgr.SpawnCompartment(new SpawnRequest(pRes.Value.CompartmentId, codeHash, 0, childBudget, RestartPolicy.OneForOne, [], "Child"));
        Assert.True(cRes.Succeeded);

        // Background child CANNOT spawn Interactive grandchild -> ERR(InvalidBudget).
        var bgTryInteractive = mgr.SpawnCompartment(new SpawnRequest(
            cRes.Value!.CompartmentId,
            codeHash,
            0,
            new BudgetSlice(2_000, 500, 65536, 2, 4, PriorityClass.Interactive, TilePlacement.AutoSpread),
            RestartPolicy.TerminateSilent,
            [],
            "IllegalGrandchild"));
        Assert.Equal(KernelErrorCodes.InvalidBudget, bgTryInteractive.ErrorCode);

        // Valid grandchild carved from child.
        var grandBudget = new BudgetSlice(3_000, 500, 256 * 1024, 2, 4, PriorityClass.Background, TilePlacement.PinTile, TileMask: 0x04UL);
        var gRes = mgr.SpawnCompartment(new SpawnRequest(cRes.Value.CompartmentId, codeHash, 0, grandBudget, RestartPolicy.TerminateSilent, [], "Grandchild"));
        Assert.True(gRes.Succeeded);

        Assert.True(mgr.TryGetCompartment(pRes.Value.CompartmentId, out var pComp));
        Assert.True(mgr.TryGetCompartment(cRes.Value.CompartmentId, out var cComp));
        Assert.True(mgr.RootCompartment.Budget.CheckConservation());
        Assert.True(pComp!.Budget.CheckConservation());
        Assert.True(cComp!.Budget.CheckConservation());

        // AdjustBudget: grow parent within root headroom, then fail when exceeding headroom.
        var grownParent = parentBudget with { StepsPerEpoch = 25_000, MaxBufferBytes = 5 * 1024 * 1024 };
        Assert.True(mgr.AdjustBudget(pRes.Value.ControlCap, pRes.Value.CompartmentId, grownParent).Succeeded);
        Assert.Equal(25_000UL, mgr.RootCompartment.Budget.Available.StepsPerEpoch);
        Assert.True(mgr.RootCompartment.Budget.CheckConservation());
        Assert.True(pComp.Budget.CheckConservation());

        var overRoot = parentBudget with { StepsPerEpoch = 99_000 };
        Assert.Equal(KernelErrorCodes.QuotaExceeded, mgr.AdjustBudget(pRes.Value.ControlCap, pRes.Value.CompartmentId, overRoot).ErrorCode);

        // Shrinking parent below child allocation -> ERR(InvalidBudget).
        var underChild = parentBudget with { StepsPerEpoch = 4_000 };
        Assert.Equal(KernelErrorCodes.InvalidBudget, mgr.AdjustBudget(pRes.Value.ControlCap, pRes.Value.CompartmentId, underChild).ErrorCode);

        // Terminating parent subtree reclaims 100% of carved budget back to Root in O(subtree_size)!
        Assert.True(mgr.TerminateCompartment(pRes.Value.ControlCap, pRes.Value.CompartmentId).Succeeded);
        Assert.Equal(1, mgr.LiveCompartmentCount);
        Assert.Equal(rootBudget.StepsPerEpoch, mgr.RootCompartment.Budget.Available.StepsPerEpoch);
        Assert.Equal(rootBudget.MaxNodeSlots, mgr.RootCompartment.Budget.Available.MaxNodeSlots);
        Assert.Equal(rootBudget.MaxBufferBytes, mgr.RootCompartment.Budget.Available.MaxBufferBytes);
        Assert.Equal(rootBudget.MaxActors, mgr.RootCompartment.Budget.Available.MaxActors);
        Assert.True(mgr.RootCompartment.Budget.CheckConservation());

        // Stale control cap after subtree termination fails with CompartmentNotFound (and actor is revoked).
        Assert.False(mgr.Actors.IsCapabilityValid(cRes.Value.ControlCap.TargetActorId, cRes.Value.ControlCap.Generation));
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.QueryCompartmentStats(pRes.Value.ControlCap, pRes.Value.CompartmentId).ErrorCode);
    }

    [Fact]
    public void Verdandi_Compiled_CodeBundle_Executes_On_ChipSimulator_And_Supports_Live_Upgrade_And_Rollback()
    {
        var store = new InMemoryContentStore();
        var (hashV1, entryV1, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, ProgramV1);
        var (hashV2, entryV2, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, ProgramV2);

        var mgr = new CompartmentManager(VerifiedBootTests.CreateGenerousRootBudget(), store, chipTileCount: 4);
        var budget = new BudgetSlice(4096, 4096, 256 * 1024, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);

        // Spawn with zero initial caps (strict POLA).
        var spawn = mgr.SpawnCompartment(new SpawnRequest(0, hashV1, entryV1, budget, RestartPolicy.OneForOne, [], "VerdandiApp")).Value!;
        Assert.True(mgr.TryGetCompartment(spawn.CompartmentId, out var comp));
        Assert.Equal(0, comp!.Capabilities.LiveCount);

        // Run scheduler epochs until v1 reaches normal form (20 + 22 == 42).
        for (var e = 0; e < 5 && comp.LastNormalForm is null; e++)
        {
            mgr.RunSchedulingEpoch();
        }

        Assert.NotNull(comp.LastNormalForm);
        Assert.Equal(42L, comp.LastNormalForm!.AsI64());
        Assert.Equal(1u, comp.Revision);

        // Negative control: UpgradeCode with malformed/non-existent bundle fails with InvalidCodeBundle
        // and leaves the running compartment completely untouched!
        var badBundle = HermjollObject.CreateCodeBundle([], "NOT_VALID_LBC"u8);
        store.Put(badBundle);
        var badUpgrade = mgr.UpgradeCode(spawn.UpgradeCap, spawn.CompartmentId, badBundle.Hash, 0);
        Assert.False(badUpgrade.Succeeded);
        Assert.Equal(KernelErrorCodes.InvalidCodeBundle, badUpgrade.ErrorCode);
        Assert.Equal(hashV1, comp.CodeBundleHash);
        Assert.Equal(1u, comp.Revision);

        // Live atomic UpgradeCode to v2 (7 * 12 == 84).
        var upRes = mgr.UpgradeCode(spawn.UpgradeCap, spawn.CompartmentId, hashV2, entryV2);
        Assert.True(upRes.Succeeded);
        Assert.Equal(hashV1, upRes.Value!.PreviousCodeBundleHash);
        Assert.Equal(hashV2, upRes.Value.CurrentCodeBundleHash);
        Assert.Equal(2u, upRes.Value.Revision);

        for (var e = 0; e < 5 && comp.LastNormalForm is null; e++)
        {
            mgr.RunSchedulingEpoch();
        }

        Assert.NotNull(comp.LastNormalForm);
        Assert.Equal(84L, comp.LastNormalForm!.AsI64());

        // 1-step RollbackCode restores v1 (42).
        var rbRes = mgr.RollbackCode(spawn.UpgradeCap, spawn.CompartmentId);
        Assert.True(rbRes.Succeeded);
        Assert.Equal(hashV1, rbRes.Value!.CurrentCodeBundleHash);
        Assert.Equal(3u, rbRes.Value.Revision);

        for (var e = 0; e < 5 && comp.LastNormalForm is null; e++)
        {
            mgr.RunSchedulingEpoch();
        }

        Assert.NotNull(comp.LastNormalForm);
        Assert.Equal(42L, comp.LastNormalForm!.AsI64());
    }

    [Fact]
    public void Runaway_Background_Compartment_Never_Starves_RealtimeUi_And_Respects_TileMask_WorkStealing()
    {
        var store = new InMemoryContentStore();
        var (codeHash, entryIdx, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, ProgramV1);
        var mgr = new CompartmentManager(VerifiedBootTests.CreateGenerousRootBudget(), store, chipTileCount: 4, epochStepLimit: 2048);

        // Spawn runaway infinite-loop Background compartment pinned to tile 0 with 512 steps/epoch.
        var bgBudget = new BudgetSlice(512, 1024, 65536, 4, 16, PriorityClass.Background, TilePlacement.PinTile, TileMask: 0x1UL);
        var bgSpawn = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, 0, bgBudget, RestartPolicy.OneForOne, [], "RunawayBg", LoadIntoSimulator: false)).Value!;
        Assert.True(mgr.TryGetCompartment(bgSpawn.CompartmentId, out var bgComp));
        bgComp!.SimulateInfiniteLoop = true;
        mgr.Scheduler.EnqueueReady(bgComp);

        // Spawn RealtimeUi compositor compartment pinned to the SAME tile 0 with 1024 steps/epoch!
        var rtBudget = new BudgetSlice(1024, 1024, 65536, 4, 16, PriorityClass.RealtimeUi, TilePlacement.PinTile, TileMask: 0x1UL);
        var rtSpawn = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, 0, rtBudget, RestartPolicy.OneForOne, [], "CompositorUi", LoadIntoSimulator: false)).Value!;
        Assert.True(mgr.TryGetCompartment(rtSpawn.CompartmentId, out var rtComp));

        // Run 4 consecutive epochs: each epoch submits 800 UI frame steps; RealtimeUi MUST complete all 800 steps
        // every single epoch while Background is deterministically preempted at 512 steps/epoch!
        for (var epoch = 1; epoch <= 4; epoch++)
        {
            rtComp!.SyntheticPendingSteps = 800;
            mgr.Scheduler.EnqueueReady(rtComp);

            var summary = mgr.RunSchedulingEpoch();
            Assert.Equal(800UL, summary.RealtimeUiSteps);
            Assert.Equal(512UL, summary.BackgroundSteps);
            Assert.Equal(0UL, rtComp.SyntheticPendingSteps);
            Assert.True(summary.PreemptedCount >= 1);
        }

        Assert.Equal(3200UL, rtComp!.TotalStepsExecuted);
        Assert.Equal(2048UL, bgComp.TotalStepsExecuted);

        // Multi-tile tile_mask-respecting work stealing test: enqueue 3 spreadable compartments on tile 0
        // with tile_mask allowing tiles 0..1 only (0x3) and verify tile 1 steals while tiles 2..3 do NOT!
        var executedTiles = new HashSet<ushort>();
        var maskBudget = new BudgetSlice(256, 512, 65536, 2, 8, PriorityClass.Interactive, TilePlacement.TileMask, TileMask: 0x3UL);
        for (var i = 0; i < 3; i++)
        {
            var sp = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, 0, maskBudget, RestartPolicy.TerminateSilent, [], $"Steal{i}", LoadIntoSimulator: false)).Value!;
            mgr.TryGetCompartment(sp.CompartmentId, out var c);
            c!.SyntheticPendingSteps = 200;
            c.OnScheduledStep = (_, tileId, _) => executedTiles.Add(tileId);
            mgr.Scheduler.EnqueueReady(c, tileOverride: 0);
        }

        var stealSummary = mgr.RunSchedulingEpoch();
        Assert.True(stealSummary.WorkSteals >= 1);
        Assert.All(executedTiles, static t => Assert.True(t is 0 or 1));
    }

    [Fact]
    public void Mailbox_Overflow_Returns_MailboxFull_And_Abi_Dispatch_Checks_Capabilities()
    {
        var store = new InMemoryContentStore();
        var (codeHash, entryIdx, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, ProgramV1);
        var mgr = new CompartmentManager(VerifiedBootTests.CreateGenerousRootBudget(), store, chipTileCount: 4);

        var budget = new BudgetSlice(1024, 1024, 65536, 4, MaxMailboxMsgs: 3, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var spawnObj = mgr.DispatchAbiCommand(
            mgr.RootControlCap,
            CompartmentManagerCommandIds.SpawnCompartment,
            0,
            new SpawnRequest(0, codeHash, 0, budget, RestartPolicy.OneForOne, [], "MailboxTarget", LoadIntoSimulator: false));
        Assert.True(spawnObj.Succeeded);
        var spawn = (SpawnResult)spawnObj.Value!;

        // Freeze compartment via ABI opcode 0x0105.
        Assert.True(mgr.DispatchAbiCommand(spawn.ControlCap, CompartmentManagerCommandIds.FreezeCompartment, spawn.CompartmentId).Succeeded);

        // Sending 3 messages succeeds; 4th message fails with ERR(MailboxFull).
        Assert.True(mgr.SendMessage(spawn.CompartmentId, 0, 1, new byte[] { 1 }).Succeeded);
        Assert.True(mgr.SendMessage(spawn.CompartmentId, 0, 2, new byte[] { 2 }).Succeeded);
        Assert.True(mgr.SendMessage(spawn.CompartmentId, 0, 3, new byte[] { 3 }).Succeeded);
        var overflow = mgr.SendMessage(spawn.CompartmentId, 0, 4, new byte[] { 4 });
        Assert.False(overflow.Succeeded);
        Assert.Equal(KernelErrorCodes.MailboxFull, overflow.ErrorCode);

        // Dequeue verifies FIFO order.
        Assert.True(mgr.TryDequeueMessage(spawn.CompartmentId, out var first));
        Assert.Equal(1UL, first.Opcode);

        // Query stats via ABI opcode 0x0102 with Read-only attenuated control cap.
        var roCap = spawn.ControlCap.Attenuate(CapPermissions.Send | CapPermissions.Read);
        var statsRes = mgr.DispatchAbiCommand(roCap, CompartmentManagerCommandIds.QueryCompartmentStats, spawn.CompartmentId);
        Assert.True(statsRes.Succeeded);
        var stats = (CompartmentStats)statsRes.Value!;
        Assert.Equal(CompartmentState.Frozen, stats.State);
        Assert.Equal(2, stats.QueuedMailboxMessages);

        // Read-only cap CANNOT Resume (requires Admin) -> PermissionDenied.
        Assert.Equal(CapErrorCodes.PermissionDenied, mgr.DispatchAbiCommand(roCap, CompartmentManagerCommandIds.ResumeCompartment, spawn.CompartmentId).ErrorCode);

        // Admin cap resumes and binds supervisor via ABI opcodes 0x0106 & 0x0104.
        Assert.True(mgr.DispatchAbiCommand(spawn.ControlCap, CompartmentManagerCommandIds.ResumeCompartment, spawn.CompartmentId).Succeeded);
        Assert.True(mgr.DispatchAbiCommand(spawn.ControlCap, CompartmentManagerCommandIds.BindSupervisor, spawn.CompartmentId, (mgr.RootControlCap, RestartPolicy.FreezeForDebug)).Succeeded);

        // Unknown ABI opcode fails closed with ContractViolation.
        Assert.Equal(ErrCodes.ContractViolation, mgr.DispatchAbiCommand(spawn.ControlCap, 0x9999, spawn.CompartmentId).ErrorCode);

        // Terminate via ABI opcode 0x0101.
        Assert.True(mgr.DispatchAbiCommand(spawn.ControlCap, CompartmentManagerCommandIds.TerminateCompartment, spawn.CompartmentId, (ushort)0).Succeeded);
    }
}
