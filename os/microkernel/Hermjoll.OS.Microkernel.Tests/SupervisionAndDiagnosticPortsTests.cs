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

public sealed class SupervisionAndDiagnosticPortsTests
{
    private const string SimpleProgram = """
        func Main yields i32
            ret 123
        end
        """;

    [Fact]
    public void FaultReport_Binary_RoundTrip_And_Validation()
    {
        var report = new FaultReport(
            CompartmentId: 42,
            ActorId: 70_001,
            FaultCode: KernelErrorCodes.QuotaExceeded,
            ClockTicks: 99_999,
            CodeBundleHash: ContentHash.ComputeSha256("bundle"u8),
            TemplateIndex: 1,
            NodeSlotIndex: 55,
            RestartCount: 2,
            Diagnostic: "Exceeded max_node_slots quota");

        var bytes = report.Encode();
        Assert.Equal(FaultReport.ByteSize, bytes.Length);
        Assert.True(FaultReport.TryDecode(bytes, out var decoded));
        Assert.Equal(report, decoded);

        // Non-zero reserved field or wrong length fails closed.
        Assert.False(FaultReport.TryDecode(bytes.AsSpan(0, 10), out _));
        var badReserved = (byte[])bytes.Clone();
        badReserved[68] = 1;
        Assert.False(FaultReport.TryDecode(badReserved, out _));
    }

    [Fact]
    public void OneForOne_Restarts_Reclaims_Buffers_And_Escalates_On_RestartLimitExceeded()
    {
        var empty = new LaeradrContainer(1, 0, [], [], [], null);
        var sim = new ChipSimulator(empty, new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ValidateContainer: false));
        var bus = new PeripheralBus(sim);
        var store = new InMemoryContentStore();
        var (codeHash, _, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, SimpleProgram);

        var mgr = new CompartmentManager(
            VerifiedBootTests.CreateGenerousRootBudget(),
            store,
            actorDirectory: sim.Actors,
            clockActor: sim.ClockActor,
            peripheralBus: bus,
            chipTileCount: 1);

        var deliveredToParent = new List<FaultReport>();
        mgr.RootCompartment.Supervisor.FaultDelivered += (_, e) => deliveredToParent.Add(e.Report);

        var budget = new BudgetSlice(2048, 2048, 4096, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var spawn = mgr.SpawnCompartment(new SpawnRequest(
            0,
            codeHash,
            0,
            budget,
            RestartPolicy.OneForOne,
            [],
            "WorkerOneForOne",
            SupervisorConfig: new SupervisorConfig(MaxRestartsPerWindow: 2, RestartWindowTicks: 500))).Value!;

        // Allocate a DMA BufferCap inside the worker's quota.
        var bufRes = mgr.AllocateBuffer(spawn.CompartmentId, 1024, CapPermissions.Read | CapPermissions.Write);
        Assert.True(bufRes.Succeeded);
        Assert.Equal(1, bus.Buffers.LiveBufferCount);

        // Fault #1: OneForOne restarts worker, reclaims leaked BufferCap, bumps generation!
        var f1 = mgr.TriggerFault(spawn.CompartmentId, KernelErrorCodes.QuotaExceeded, "Transient fault 1");
        Assert.True(f1.Succeeded);
        Assert.Equal(0, bus.Buffers.LiveBufferCount);
        Assert.True(mgr.TryGetCompartment(spawn.CompartmentId, out var comp));
        Assert.Equal(CompartmentState.Running, comp!.State);
        Assert.Equal((ushort)1, comp.RestartCount);
        Assert.Equal(2u, comp.Generation);

        // Fault #2 within window -> still allowed (restarts = 2 <= 2).
        mgr.Clock.Advance(100);
        Assert.True(mgr.TriggerFault(spawn.CompartmentId, KernelErrorCodes.QuotaExceeded, "Transient fault 2").Succeeded);
        Assert.Equal((ushort)2, comp.RestartCount);
        Assert.Equal(CompartmentState.Running, comp.State);

        // Fault #3 within window -> exceeds MaxRestartsPerWindow (2) -> RestartLimitExceeded & escalates!
        mgr.Clock.Advance(100);
        var f3 = mgr.TriggerFault(spawn.CompartmentId, KernelErrorCodes.QuotaExceeded, "Crash loop fault 3");
        Assert.True(f3.Succeeded);
        Assert.Equal(KernelErrorCodes.RestartLimitExceeded, f3.Value!.FaultCode);
        Assert.False(mgr.TryGetCompartment(spawn.CompartmentId, out _));
        Assert.Contains(deliveredToParent, static r => r.FaultCode == KernelErrorCodes.RestartLimitExceeded);
        Assert.True(mgr.RootCompartment.Budget.CheckConservation());
    }

    [Fact]
    public void FreezeForDebug_Escalate_And_TerminateSilent_Supervision_Policies_Work_Deterministically()
    {
        var store = new InMemoryContentStore();
        var (codeHash, _, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, SimpleProgram);
        var injector = new ScriptedKernelFaultInjector();
        var mgr = new CompartmentManager(
            VerifiedBootTests.CreateGenerousRootBudget(),
            store,
            faultInjector: injector,
            chipTileCount: 2);

        var budget = new BudgetSlice(1024, 1024, 4096, 2, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);

        // 1. FreezeForDebug via InjectCompartmentTrap: preserves InspectPort, rejects mutations with CompartmentFrozen.
        var debugSpawn = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, 0, budget, RestartPolicy.FreezeForDebug, [], "DebugTarget", LoadIntoSimulator: false)).Value!;
        mgr.TryGetCompartment(debugSpawn.CompartmentId, out var debugComp);
        debugComp!.SyntheticPendingSteps = 100;
        mgr.Scheduler.EnqueueReady(debugComp);

        injector.TrapCompartmentId = debugSpawn.CompartmentId;
        injector.TrapAtStep = 5;
        injector.TrapFaultCode = ErrCodes.ContractViolation;
        injector.RemainingTraps = 1;

        var epochSummary = mgr.RunSchedulingEpoch();
        Assert.Equal(1, epochSummary.FaultedCount);
        Assert.Equal(CompartmentState.FrozenFault, debugComp.State);

        // Mutations rejected with CompartmentFrozen while FrozenFault.
        Assert.Equal(KernelErrorCodes.CompartmentFrozen, mgr.AdjustBudget(debugSpawn.ControlCap, debugSpawn.CompartmentId, budget).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentFrozen, mgr.AllocateBuffer(debugSpawn.CompartmentId, 128, CapPermissions.Read).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentFrozen, mgr.SpawnActorInCompartment(debugSpawn.CompartmentId).ErrorCode);

        // InspectPort snapshot remains readable!
        var inspectRes = mgr.OpenInspectPort(debugSpawn.InspectCap, debugSpawn.CompartmentId);
        Assert.True(inspectRes.Succeeded);
        var profile = inspectRes.Value!.GetMemoryAndStepProfile();
        Assert.Equal(CompartmentState.FrozenFault, profile.State);
        Assert.Equal(5UL, profile.TotalStepsExecuted);
        Assert.NotEqual(ContentHash.Zero, inspectRes.Value.GetReplayCheckpointHash());

        // Resume restores Running state.
        Assert.True(mgr.ResumeCompartment(debugSpawn.ControlCap, debugSpawn.CompartmentId).Succeeded);
        Assert.Equal(CompartmentState.Running, debugComp.State);

        // 2. Escalate via InjectQuotaExhaustion: terminates compartment & notifies parent supervisor.
        var escSpawn = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, 0, budget, RestartPolicy.Escalate, [], "EscalateTarget", LoadIntoSimulator: false)).Value!;
        injector.QuotaExhaustionCompartmentId = escSpawn.CompartmentId;
        var allocFail = mgr.AllocateBuffer(escSpawn.CompartmentId, 64, CapPermissions.Read);
        Assert.Equal(KernelErrorCodes.QuotaExceeded, allocFail.ErrorCode);
        Assert.False(mgr.TryGetCompartment(escSpawn.CompartmentId, out _));
        Assert.Contains(mgr.RootCompartment.Supervisor.Reports, r => r.CompartmentId == escSpawn.CompartmentId && r.FaultCode == KernelErrorCodes.QuotaExceeded);
        injector.QuotaExhaustionCompartmentId = null;

        // 3. TerminateSilent via MaxStepBurst watchdog: terminates cleanly without notifying parent supervisor.
        var parentReportsBefore = mgr.RootCompartment.Supervisor.Reports.Count;
        var silentSpawn = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, 0, budget, RestartPolicy.TerminateSilent, [], "EphemeralWorker", MaxStepBurst: 10, LoadIntoSimulator: false)).Value!;
        mgr.TryGetCompartment(silentSpawn.CompartmentId, out var silentComp);
        silentComp!.SimulateInfiniteLoop = true;
        mgr.Scheduler.EnqueueReady(silentComp);
        mgr.RunSchedulingEpoch();

        Assert.False(mgr.TryGetCompartment(silentSpawn.CompartmentId, out _));
        Assert.Equal(parentReportsBefore, mgr.RootCompartment.Supervisor.Reports.Count);
        Assert.True(mgr.RootCompartment.Budget.CheckConservation());
    }

    [Fact]
    public void LogStream_CreditGated_Push_DropAccounting_And_InspectPort_Confinement()
    {
        var store = new InMemoryContentStore();
        var (codeHash, _, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, SimpleProgram);
        var mgr = new CompartmentManager(VerifiedBootTests.CreateGenerousRootBudget(), store, chipTileCount: 2);

        // Seed compartment with sensitive L1 HardwareCap and L2 ReadCap (containing secret 256-bit AEAD key).
        var secretLeaf = HermjollObject.CreateRawLeaf("top-secret-keyed-data"u8);
        var (_, readCap) = ObjectEncryption.Encrypt(secretLeaf);
        Span<byte> secretKeyBytes = stackalloc byte[ReadCap.KeyByteLength];
        readCap.WriteKeyTo(secretKeyBytes);

        mgr.Actors.RegisterActor(12_345, hostTileId: 0, initialGeneration: 7);
        var hwCap = new CapabilityToken(TargetActorId: 12_345, Generation: 7, CapPermissions.Send | CapPermissions.Read);
        var initialCaps = new[]
        {
            OsCap.FromHardware(hwCap, OsResourceKind.StorageScope, "PrivateVault"),
            OsCap.FromReadCap(readCap, "SecretDoc"),
        };

        var budget = new BudgetSlice(2048, 2048, 65536, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var spawn = mgr.SpawnCompartment(new SpawnRequest(
            0,
            codeHash,
            0,
            budget,
            RestartPolicy.OneForOne,
            initialCaps,
            "ConfinedSvc",
            LogRingCapacityBytes: 128)).Value!;

        // 1. LogStream credit-gated push + drop accounting with zero producer stall.
        var logRes = mgr.OpenLogStream(spawn.LogCap, spawn.CompartmentId);
        Assert.True(logRes.Succeeded);
        var log = logRes.Value!;

        var pushed = new List<LogEntry>();
        var subId = log.Subscribe(initialCredits: 2, pushed.Add);
        Assert.True(log.IsSubscribed);

        log.Append(10, LogSeverity.Info, 1, "msg-1");
        log.Append(20, LogSeverity.Info, 1, "msg-2");
        Assert.Equal(2, pushed.Count);
        Assert.Equal(0u, log.AvailableCredits);

        // With 0 credits, slow viewer never stalls producer; ring buffer (128 B) evicts oldest and tracks DroppedCount!
        for (var i = 0; i < 10; i++)
        {
            log.Append(30 + (ulong)i, LogSeverity.Warning, 2, $"buffered-overflow-message-{i:D2}");
        }

        Assert.True(log.DroppedCount > 0);
        Assert.True(log.UsedBytes <= log.RingCapacityBytes);
        Assert.NotEmpty(log.ReadSnapshot());

        // Granting credits flushes surviving buffered entries cleanly.
        Assert.True(log.GrantCredits(subId, 10));
        Assert.True(pushed.Count > 2);
        Assert.True(log.Unsubscribe(subId));
        Assert.False(log.IsSubscribed);

        // 2. InspectPort confinement: returns truthful CapDescriptor inventory with ZERO secrets!
        var inspectRes = mgr.OpenInspectPort(spawn.InspectCap, spawn.CompartmentId);
        Assert.True(inspectRes.Succeeded);
        var inspect = inspectRes.Value!;
        Assert.Equal(codeHash, inspect.GetCodeBundleHash());
        Assert.Single(inspect.ListActors());

        var inventory = inspect.ReadCapabilityInventory();
        Assert.Equal(2, inventory.Length);
        Assert.Contains(inventory, static d => d.DisplayLabel == "PrivateVault" && d.EffectivePerms == (CapPermissions.Send | CapPermissions.Read));
        Assert.Contains(inventory, static d => d.DisplayLabel == "SecretDoc" && d.ResourceKind == OsResourceKind.ReadOnlyObject);

        // Verify serialized descriptors contain ZERO bytes of the secret AEAD key!
        foreach (var desc in inventory)
        {
            var encoded = desc.Encode();
            Assert.Equal(-1, encoded.AsSpan().IndexOf(secretKeyBytes));
        }

        // Wrong port cap fails ScopeViolation.
        Assert.Equal(CapErrorCodes.ScopeViolation, mgr.OpenInspectPort(spawn.LogCap, spawn.CompartmentId).ErrorCode);
        Assert.Equal(CapErrorCodes.ScopeViolation, mgr.OpenLogStream(spawn.InspectCap, spawn.CompartmentId).ErrorCode);
    }
}
