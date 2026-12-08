using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Microkernel.Tests;

public sealed class AuditRegressionTests
{
    private const string SmallProgram = """
        func Main yields i32
            ret 1 + 2
        end
        """;

    private const string LargerProgram = """
        func Main yields i32
            let a = (1 + 2) + (3 + 4)
            let b = (5 + 6) + (7 + 8)
            let c = (9 + 10) + (11 + 12)
            ret a + b + c
        end
        """;

    [Fact]
    public void Defect01_Attenuate_Cannot_Reset_Or_Amplify_Parent_Stateful_Caveats()
    {
        var actors = new ActorDirectory();
        actors.RegisterActor(50, 0, 1);
        var table = new CapabilityTable(actors);

        var rootHandle = table.Insert(OsCap.FromHardware(new CapabilityToken(50, 1, CapPermissions.All)));
        var parentRes = table.Attenuate(
            rootHandle,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate,
            [Caveat.CreateMaxUses(2), Caveat.CreateQuotaBytes(100), Caveat.CreateBudgetCap(1, 50)]);
        Assert.True(parentRes.Succeeded);
        var parentHandle = parentRes.Value.AttenuatedHandle;

        var ctx = new CaveatEvaluationContext(ClockTicks: 10, TransferBytes: 60, CurrencyId: 1, SpendMicrounits: 30);

        // Consume 1 use, 60 bytes, 30 microunits on parent.
        Assert.Equal(CapErrorCodes.None, table.Authorize(parentHandle, CapPermissions.Send, ctx));

        // Attenuate to child (even attempting to attach a wider MaxUses(10) / QuotaBytes(500)) — parent segment MUST still enforce!
        var childRes = table.Attenuate(
            parentHandle,
            CapPermissions.Send | CapPermissions.Read,
            [Caveat.CreateMaxUses(10), Caveat.CreateQuotaBytes(500)]);
        Assert.True(childRes.Succeeded);
        var childHandle = childRes.Value.AttenuatedHandle;

        // Child attempting 60 bytes exceeds parent's remaining 40 bytes -> QuotaExceeded (and MUST NOT burn MaxUses)!
        Assert.Equal(CapErrorCodes.QuotaExceeded, table.Authorize(childHandle, CapPermissions.Send, ctx));

        // Child with 30 bytes & 20 microunits succeeds (consuming the 2nd and final parent use!).
        var smallCtx = new CaveatEvaluationContext(ClockTicks: 11, TransferBytes: 30, CurrencyId: 1, SpendMicrounits: 20);
        Assert.Equal(CapErrorCodes.None, table.Authorize(childHandle, CapPermissions.Send, smallCtx));

        // Both child AND parent are now exhausted (zero amplification)!
        Assert.Equal(CapErrorCodes.Exhausted, table.Authorize(childHandle, CapPermissions.Send, smallCtx));
        Assert.Equal(CapErrorCodes.Exhausted, table.Authorize(parentHandle, CapPermissions.Send, smallCtx));
    }

    [Fact]
    public void Defect02_Nested_Membrane_And_Caretaker_RevokeHandle_Cut_All_Descendants_Atomically()
    {
        var actors = new ActorDirectory();
        actors.RegisterActor(60, 0, 1);
        var table = new CapabilityTable(actors);
        var ctx = new CaveatEvaluationContext(ClockTicks: 10);

        var h0 = table.Insert(OsCap.FromHardware(new CapabilityToken(60, 1, CapPermissions.All)));

        // Nested membranes: outer M1 wraps h0 -> h1; inner M2 wraps h1 -> h2.
        var m1 = table.WrapInMembrane([h0]).Value;
        var h1 = m1.WrappedHandles[0];
        var m2 = table.WrapInMembrane([h1]).Value;
        var h2 = m2.WrappedHandles[0];

        Assert.Equal(CapErrorCodes.None, table.Authorize(h2, CapPermissions.Send, ctx));
        // Revoking OUTER M1 MUST cut BOTH h1 and nested h2 in O(1)!
        Assert.True(m1.RevokeHandle.Revoke());
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(h1, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(h2, CapPermissions.Send, ctx));

        // Caretaker RevokeHandle backed by chained Membrane cuts further attenuated & wrapped descendants!
        var k1 = table.Attenuate(h0, CapPermissions.Send | CapPermissions.Attenuate, createCaretakerRevokeHandle: true).Value;
        var k2 = table.Attenuate(k1.AttenuatedHandle, CapPermissions.Send | CapPermissions.Attenuate).Value;
        var k3 = table.WrapInMembrane([k2.AttenuatedHandle]).Value;

        Assert.Equal(CapErrorCodes.None, table.Authorize(k3.WrappedHandles[0], CapPermissions.Send, ctx));
        Assert.True(k1.RevokeHandle!.Revoke());
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(k1.AttenuatedHandle, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(k2.AttenuatedHandle, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(k3.WrappedHandles[0], CapPermissions.Send, ctx));

        // Atomic WrapInMembrane pre-validation: partial failure MUST leak zero slots!
        var liveBefore = table.LiveCount;
        var failedWrap = table.WrapInMembrane([h0, k1.AttenuatedHandle]);
        Assert.False(failedWrap.Succeeded);
        Assert.Equal(CapErrorCodes.Revoked, failedWrap.ErrorCode);
        Assert.Equal(liveBefore, table.LiveCount);
    }

    [Fact]
    public void Defect03_Direct_L3_OsCap_FromToken_Enforces_FailClosed_CapToken_Verify()
    {
        var issuer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var target = FlipAddr.Derive(SigAlg.Ed25519, issuer.PublicKey.Span);
        var table = new CapabilityTable();

        // 1. Direct L3 token with tampered signature -> ERR(InvalidToken).
        var validTok = CapToken.IssueRoot(
            issuer,
            target,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate,
            1,
            notAfterTicks: 500,
            1,
            OsResourceKind.Actor,
            CapTokenFlags.Delegatable | CapTokenFlags.Bearer,
            ContentHash.Zero,
            [Caveat.CreateMaxUses(2)]).Value!;
        var tamperedBytes = validTok.Encode();
        tamperedBytes[^1] ^= 0xFF;
        Assert.True(CapToken.TryDecode(tamperedBytes, out var tamperedTok, out _));

        var hBadSig = table.Insert(OsCap.FromToken(tamperedTok!));
        var ctx = new CaveatEvaluationContext(ClockTicks: 100);
        Assert.Equal(CapErrorCodes.InvalidToken, table.Authorize(hBadSig, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.InvalidToken, table.AuthorizeAndInvoke(hBadSig, CapPermissions.Send, ctx).ErrorCode);

        // 2. Direct L3 token with unknown caveat -> ERR(UnsupportedCaveat).
        var badCavTok = CapToken.IssueRoot(
            issuer,
            target,
            CapPermissions.Send,
            1,
            500,
            2,
            OsResourceKind.Actor,
            CapTokenFlags.Bearer,
            ContentHash.Zero,
            [Caveat.CreateRaw(0x7FFF, [1])]).Value!;
        var hBadCav = table.Insert(OsCap.FromToken(badCavTok));
        Assert.Equal(CapErrorCodes.UnsupportedCaveat, table.Authorize(hBadCav, CapPermissions.Send, ctx));

        // 3. Direct L3 token enforces Expiry and shared stateful MaxUses(2) even after Attenuate!
        var hGood = table.Insert(OsCap.FromToken(validTok));
        Assert.Equal(CapErrorCodes.Expired, table.Authorize(hGood, CapPermissions.Send, ctx with { ClockTicks = 501 }));
        Assert.Equal(CapErrorCodes.None, table.Authorize(hGood, CapPermissions.Send, ctx));

        var hAtten = table.Attenuate(hGood, CapPermissions.Send).Value.AttenuatedHandle;
        Assert.Equal(CapErrorCodes.None, table.Authorize(hAtten, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Exhausted, table.Authorize(hAtten, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Exhausted, table.Authorize(hGood, CapPermissions.Send, ctx));
    }

    [Fact]
    public void Defect04_Strict_Hierarchical_Budget_Conservation_Enforces_UncommittedAvailable_And_AvailableSteps()
    {
        var store = new InMemoryContentStore();
        var (codeHash, entryIdx, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, SmallProgram);
        var rootBudget = new BudgetSlice(10_000, 2000, 1024 * 1024, 20, 32, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);
        var mgr = new CompartmentManager(rootBudget, store, chipTileCount: 2);

        // Parent has 2000 steps/epoch, 1024 buffer bytes, 3 actors (1 used by primary actor => 2 uncommitted).
        var pBudget = new BudgetSlice(2000, 500, 1024, MaxActors: 3, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var pSpawn = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, pBudget, RestartPolicy.OneForOne, [], "Parent", LoadIntoSimulator: false)).Value!;

        // Parent locally consumes 512 buffer bytes and 1 more actor (so LocalUsedActors = 2, uncommitted = 1; uncommitted buffer = 512).
        Assert.True(mgr.AllocateBuffer(pSpawn.CompartmentId, 512, CapPermissions.Read).Succeeded);
        Assert.True(mgr.SpawnActorInCompartment(pSpawn.CompartmentId).Succeeded);

        // Child asking for 600 buffer bytes (> uncommitted 512) MUST fail QuotaExceeded!
        var overBufChild = new BudgetSlice(1024, 100, 600, MaxActors: 1, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);
        Assert.Equal(KernelErrorCodes.QuotaExceeded, mgr.SpawnCompartment(new SpawnRequest(pSpawn.CompartmentId, codeHash, entryIdx, overBufChild, RestartPolicy.TerminateSilent, [], "OverBuf", LoadIntoSimulator: false)).ErrorCode);

        // Child asking for 2 actors (> uncommitted 1) MUST fail QuotaExceeded!
        var overActorChild = new BudgetSlice(1024, 100, 256, MaxActors: 2, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);
        Assert.Equal(KernelErrorCodes.QuotaExceeded, mgr.SpawnCompartment(new SpawnRequest(pSpawn.CompartmentId, codeHash, entryIdx, overActorChild, RestartPolicy.TerminateSilent, [], "OverActor", LoadIntoSimulator: false)).ErrorCode);

        // Valid child taking 1200 steps, 256 buffer, 1 actor succeeds; parent Available.StepsPerEpoch == 800!
        var validChild = new BudgetSlice(1200, 100, 256, MaxActors: 1, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var cSpawn = mgr.SpawnCompartment(new SpawnRequest(pSpawn.CompartmentId, codeHash, entryIdx, validChild, RestartPolicy.TerminateSilent, [], "ValidChild", LoadIntoSimulator: false)).Value!;

        // Growing child's buffer to 600 (> parent's remaining uncommitted 256) MUST fail QuotaExceeded!
        Assert.Equal(KernelErrorCodes.QuotaExceeded, mgr.AdjustBudget(cSpawn.ControlCap, cSpawn.CompartmentId, validChild with { MaxBufferBytes = 600 }).ErrorCode);

        // Verify epoch steps cannot be multiplied across parent + child: parent has 800, child has 1200 -> sum == 2000!
        mgr.TryGetCompartment(pSpawn.CompartmentId, out var pComp);
        mgr.TryGetCompartment(cSpawn.CompartmentId, out var cComp);
        Assert.Equal(800UL, pComp!.Budget.Available.StepsPerEpoch);
        Assert.Equal(800UL, pComp.Budget.EpochStepsRemaining);
        Assert.True(pComp.Budget.CheckConservation());

        pComp.SimulateInfiniteLoop = true;
        cComp!.SimulateInfiniteLoop = true;
        mgr.Scheduler.EnqueueReady(pComp);
        mgr.Scheduler.EnqueueReady(cComp);

        for (var e = 0; e < 3; e++)
        {
            var sum = mgr.RunSchedulingEpoch();
            Assert.Equal(2000UL, sum.InteractiveSteps);
        }

        Assert.Equal(2400UL, pComp.TotalStepsExecuted);
        Assert.Equal(3600UL, cComp.TotalStepsExecuted);
    }

    [Fact]
    public void Defect05_SpawnCompartment_Enforces_POLA_TargetMatch_RestartPolicy_And_LogRingCap()
    {
        var store = new InMemoryContentStore();
        var (codeHash, entryIdx, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, SmallProgram);
        var mgr = new CompartmentManager(VerifiedBootTests.CreateGenerousRootBudget(), store, chipTileCount: 4);

        var parentBudget = new BudgetSlice(8192, 2048, 4096, 8, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var parentSpawn = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, parentBudget, RestartPolicy.OneForOne, [], "Parent", LoadIntoSimulator: false)).Value!;
        mgr.TryGetCompartment(parentSpawn.CompartmentId, out var parentComp);

        // Give parent a hardware capability wrapped in a Membrane + MaxUses(2) caveat.
        mgr.Actors.RegisterActor(777, 0, 1);
        var baseH = parentComp!.Capabilities.Insert(OsCap.FromHardware(new CapabilityToken(777, 1, CapPermissions.All)));
        var attenH = parentComp.Capabilities.Attenuate(baseH, CapPermissions.Send | CapPermissions.Read, [Caveat.CreateMaxUses(2)]).Value.AttenuatedHandle;
        var wrapped = parentComp.Capabilities.WrapInMembrane([attenH]).Value;
        var parentMembraneHandle = wrapped.WrappedHandles[0];

        var childBudget = new BudgetSlice(2048, 512, 1024, 2, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);

        // 1. Non-root parent attempting to conjure an arbitrary raw OsCap -> ERR(PermissionDenied)!
        var forgedCap = OsCap.FromHardware(new CapabilityToken(0, 1, CapPermissions.All), OsResourceKind.Device, "ForgedDirAdmin");
        var conjureFail = mgr.SpawnCompartment(new SpawnRequest(
            parentSpawn.CompartmentId,
            codeHash,
            entryIdx,
            childBudget,
            RestartPolicy.TerminateSilent,
            [forgedCap],
            "ForgedChild",
            LoadIntoSimulator: false));
        Assert.Equal(CapErrorCodes.PermissionDenied, conjureFail.ErrorCode);

        // 2. DispatchAbiCommand targetCompartmentId != ParentCompartmentId -> ERR(ScopeViolation)!
        var mismatchAbi = mgr.DispatchAbiCommand(
            parentSpawn.ControlCap,
            CompartmentManagerCommandIds.SpawnCompartment,
            targetCompartmentId: 999,
            new SpawnRequest(parentSpawn.CompartmentId, codeHash, entryIdx, childBudget, RestartPolicy.TerminateSilent, [], "Mismatch", LoadIntoSimulator: false));
        Assert.Equal(CapErrorCodes.ScopeViolation, mismatchAbi.ErrorCode);

        // 3. Invalid RestartPolicy -> ContractViolation; LogRingCapacityBytes > MaxBufferBytes -> QuotaExceeded; <= 0 -> InvalidBudget.
        Assert.Equal(ErrCodes.ContractViolation, mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, childBudget, (RestartPolicy)99, [], "BadPolicy", LoadIntoSimulator: false)).ErrorCode);
        Assert.Equal(KernelErrorCodes.QuotaExceeded, mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, childBudget, RestartPolicy.TerminateSilent, [], "HugeLog", LoadIntoSimulator: false, LogRingCapacityBytes: 2048)).ErrorCode);
        Assert.Equal(KernelErrorCodes.InvalidBudget, mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, childBudget, RestartPolicy.TerminateSilent, [], "ZeroLog", LoadIntoSimulator: false, LogRingCapacityBytes: 0)).ErrorCode);

        // 4. Non-root parent transferring live handle via InitialCapHandles preserves Membrane & shared MaxUses(2)!
        var childSpawn = mgr.SpawnCompartment(new SpawnRequest(
            parentSpawn.CompartmentId,
            codeHash,
            entryIdx,
            childBudget,
            RestartPolicy.TerminateSilent,
            [],
            "ConfinedChild",
            LoadIntoSimulator: false,
            InitialCapHandles: [parentMembraneHandle])).Value!;
        mgr.TryGetCompartment(childSpawn.CompartmentId, out var childComp);

        // Child handle is slot 0, gen 1 => 0x0001_0000u.
        const uint childHandle = 0x0001_0000u;
        var ctx = new CaveatEvaluationContext(ClockTicks: 10);
        Assert.Equal(CapErrorCodes.None, childComp!.Capabilities.Authorize(childHandle, CapPermissions.Send, ctx));
        // Parent now has only 1 use left!
        Assert.Equal(CapErrorCodes.None, parentComp.Capabilities.Authorize(parentMembraneHandle, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Exhausted, childComp.Capabilities.Authorize(childHandle, CapPermissions.Send, ctx));

        // Revoking parent's Membrane also cuts child's transferred cap immediately with ERR(Revoked)!
        wrapped.RevokeHandle.Revoke();
        Assert.Equal(CapErrorCodes.Revoked, childComp.Capabilities.Authorize(childHandle, CapPermissions.Send, ctx));

        // Attempting to transfer an already-revoked handle fails SpawnCompartment with ERR(Revoked).
        Assert.Equal(CapErrorCodes.Revoked, mgr.SpawnCompartment(new SpawnRequest(
            parentSpawn.CompartmentId,
            codeHash,
            entryIdx,
            childBudget,
            RestartPolicy.TerminateSilent,
            [],
            "RevokedTransfer",
            LoadIntoSimulator: false,
            InitialCapHandles: [parentMembraneHandle])).ErrorCode);
    }

    [Fact]
    public void Defect06_Atomic_TwoPhase_Caveat_Commit_Across_Local_Caretaker_And_CapBridge()
    {
        var issuer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var target = FlipAddr.Derive(SigAlg.Ed25519, issuer.PublicKey.Span);
        ulong serviceRevEpoch = 5; // Initially revoked!

        var token = CapToken.IssueRoot(
            issuer,
            target,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate,
            revocationEpoch: 1,
            notAfterTicks: 10_000,
            1,
            OsResourceKind.SignedRoot,
            CapTokenFlags.Delegatable | CapTokenFlags.Bearer,
            ContentHash.Zero).Value!;

        var table = new CapabilityTable();
        var (bridgeH, _) = table.RegisterCapBridge(new CapBridgeBinding(
            token,
            static _ => CapResult.Ok(new CapInvocationResponse(new byte[] { 1 })),
            currentRevocationEpochProvider: () => serviceRevEpoch));

        // Wrap bridge with local caretaker MaxUses(2).
        var caretH = table.Attenuate(bridgeH, CapPermissions.Send, [Caveat.CreateMaxUses(2)]).Value.AttenuatedHandle;
        var ctx = new CaveatEvaluationContext(ClockTicks: 100);

        // Failing remote verification MUST NOT burn local MaxUses(2)!
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(caretH, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Revoked, table.AuthorizeAndInvoke(caretH, CapPermissions.Send, ctx).ErrorCode);

        // Once token is valid again, BOTH 2 uses MUST still be available!
        serviceRevEpoch = 1;
        Assert.Equal(CapErrorCodes.None, table.Authorize(caretH, CapPermissions.Send, ctx));
        Assert.True(table.AuthorizeAndInvoke(caretH, CapPermissions.Send, ctx).Succeeded);
        Assert.Equal(CapErrorCodes.Exhausted, table.Authorize(caretH, CapPermissions.Send, ctx));
    }

    [Fact]
    public void Defect07_KernelBoot_Preserves_EdgeActor2_RollsBack_Cleanly_And_Rejects_Duplicate_Names()
    {
        var empty = new LaeradrContainer(1, 0, [], [], [], null);
        var sim = new ChipSimulator(empty, new SimulatorConfig(MeshWidth: 2, MeshHeight: 2, ValidateContainer: false));
        var bus = new PeripheralBus(sim);

        // First peripheral gets ActorId == 2 (DeviceDirectoryEdgeActor.FirstPeripheralActorId).
        var display = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, sim.ClockActor);
        Assert.Equal(2u, display.ActorId);
        bus.AttachPeripheral(display);

        var store = new InMemoryContentStore();
        var (codeHash, _, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, SmallProgram);
        var rootKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var anchor = new BootTrustAnchor(rootKey);
        var svcBudget = new BudgetSlice(2048, 1024, 65536, 4, 16, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);

        var manifest = new BootManifest(1, 0, 1, [
            new BootServiceEntry(KernelBoot.WorkspaceCompositorServiceName, codeHash, svcBudget, BootDeviceGrants.Display | BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.RealtimeUi),
        ]);
        var signedRoot = manifest.SignAndStore(rootKey, store);

        // 1. Failed boot (tamper) MUST cleanly roll back DeviceDirectory subscription & sink!
        var tamperInjector = new ScriptedKernelFaultInjector { TamperBootManifest = true };
        var failRes = KernelBoot.Boot(bus, store, signedRoot.Hash, anchor, VerifiedBootTests.CreateGenerousRootBudget(), faultInjector: tamperInjector);
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, failRes.ErrorCode);
        Assert.False(bus.Directory.Subscription.IsSubscribed);

        // 2. Subsequent valid boot on the EXACT SAME PeripheralBus MUST succeed AND preserve DisplayEdgeActor at actorId = 2!
        var okRes = KernelBoot.Boot(bus, store, signedRoot.Hash, anchor, VerifiedBootTests.CreateGenerousRootBudget());
        Assert.True(okRes.Succeeded);
        Assert.True(sim.Actors.TryGetActor(2, out var actor2));
        Assert.Same(display, actor2!.EdgeActor);

        // Verify DisplayEdgeActor at actorId = 2 responds to a real PeripheralBus command via ReclaimAndReset!
        var reclaimedDisplay = okRes.Value!.ReclaimAndResetDevice(display.DeviceId);
        Assert.True(reclaimedDisplay.Succeeded);
        var getCapsResp = bus.Send(reclaimedDisplay.Value, DisplayCommandIds.GetDisplayInfo);
        Assert.True(getCapsResp.Succeeded);

        // 3. BootManifest.TryDecodePayload directly rejects duplicate service names.
        var dupPayload = new BootManifest(1, 0, 1, [
            new BootServiceEntry("Same", codeHash, svcBudget, BootDeviceGrants.None, RestartPolicy.OneForOne, PriorityClass.RealtimeUi),
            new BootServiceEntry("Same", codeHash, svcBudget, BootDeviceGrants.None, RestartPolicy.OneForOne, PriorityClass.RealtimeUi),
        ]).EncodePayload();
        Assert.False(BootManifest.TryDecodePayload(dupPayload, out _, out var dupErr));
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, dupErr);
    }

    [Fact]
    public void Defect07_Stage2_Boot_Failure_Leaves_Devices_Unclaimed_And_Allows_Clean_Subsequent_Boot()
    {
        var empty = new LaeradrContainer(1, 0, [], [], [], null);
        var sim = new ChipSimulator(empty, new SimulatorConfig(MeshWidth: 2, MeshHeight: 2, ValidateContainer: false));
        var bus = new PeripheralBus(sim);

        var display = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, sim.ClockActor);
        bus.AttachPeripheral(display);

        var store = new InMemoryContentStore();
        var (codeHash, _, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, LargerProgram);
        var rootKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var anchor = new BootTrustAnchor(rootKey);

        // Stage-2 failure trigger: MaxNodeSlots = 1 passes Stage-1 budget carve-out, then fails Stage-2
        // SpawnCompartment simulator load with QuotaExceeded!
        var tooTightSlotsBudget = new BudgetSlice(2048, MaxNodeSlots: 1, 65536, 4, 16, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);
        var failingManifest = new BootManifest(1, 0, 1, [
            new BootServiceEntry(
                KernelBoot.WorkspaceCompositorServiceName,
                codeHash,
                tooTightSlotsBudget,
                BootDeviceGrants.Display | BootDeviceGrants.Clock,
                RestartPolicy.OneForOne,
                PriorityClass.RealtimeUi),
        ]);
        var failingRoot = failingManifest.SignAndStore(rootKey, store);

        var stage2Fail = KernelBoot.Boot(
            bus,
            store,
            failingRoot.Hash,
            anchor,
            VerifiedBootTests.CreateGenerousRootBudget(),
            loadServicesIntoSimulator: true);

        Assert.False(stage2Fail.Succeeded);
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, stage2Fail.ErrorCode);
        Assert.False(bus.Directory.Subscription.IsSubscribed);

        // Both Display and Clock MUST remain DeviceState.Unclaimed after Stage-2 rollback!
        var snapshot = bus.Directory.GetManifestSnapshot();
        var displayDesc = snapshot.Devices.Single(static d => d.DeviceKind == DeviceKind.Display);
        var clockDesc = snapshot.Devices.Single(static d => d.DeviceKind == DeviceKind.Clock);
        Assert.Equal(DeviceState.Unclaimed, displayDesc.State);
        Assert.Equal(DeviceState.Unclaimed, clockDesc.State);

        // Subsequent valid boot on the EXACT SAME PeripheralBus MUST succeed and grant Display + Clock!
        var validBudget = new BudgetSlice(2048, MaxNodeSlots: 1024, 65536, 4, 16, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);
        var validManifest = new BootManifest(1, 0, 2, [
            new BootServiceEntry(
                KernelBoot.WorkspaceCompositorServiceName,
                codeHash,
                validBudget,
                BootDeviceGrants.Display | BootDeviceGrants.Clock,
                RestartPolicy.OneForOne,
                PriorityClass.RealtimeUi),
        ]);
        var validRoot = validManifest.SignAndStore(rootKey, store);

        var okBoot = KernelBoot.Boot(
            bus,
            store,
            validRoot.Hash,
            anchor,
            VerifiedBootTests.CreateGenerousRootBudget(),
            loadServicesIntoSimulator: true);

        Assert.True(okBoot.Succeeded);
        var wsSpawn = okBoot.Value!.Services[KernelBoot.WorkspaceCompositorServiceName];
        Assert.True(okBoot.Value.CompartmentManager.TryGetCompartment(wsSpawn.CompartmentId, out var wsComp));
        var inventory = wsComp!.InspectPort.ReadCapabilityInventory();
        Assert.Contains(inventory, static d => d.ResourceKind == OsResourceKind.DisplaySurface);
        Assert.Contains(inventory, static d => d.ResourceKind == OsResourceKind.Clock);
    }

    [Fact]
    public void Defect08_TileMask_ShiftWrap_And_Stale_Scheduler_Queue_After_AdjustBudget()
    {
        var store = new InMemoryContentStore();
        var (codeHash, entryIdx, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, SmallProgram);
        var mgr = new CompartmentManager(VerifiedBootTests.CreateGenerousRootBudget(), store, chipTileCount: 4);

        var rtBudget = new BudgetSlice(1024, 1024, 65536, 4, 16, PriorityClass.RealtimeUi, TilePlacement.PinTile, TileMask: 0x1UL);
        var spawn = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, rtBudget, RestartPolicy.OneForOne, [], "Shifted", LoadIntoSimulator: false)).Value!;
        mgr.TryGetCompartment(spawn.CompartmentId, out var comp);

        // 1. preferredTileId = 64 / 65 MUST fail InvalidBudget (never shift-wrap 1UL << 64 to tile 0!).
        Assert.Equal(KernelErrorCodes.InvalidBudget, mgr.SpawnActorInCompartment(spawn.CompartmentId, preferredTileId: 64).ErrorCode);
        Assert.Equal(KernelErrorCodes.InvalidBudget, mgr.SpawnActorInCompartment(spawn.CompartmentId, preferredTileId: 65).ErrorCode);

        // 2. Enqueue as RealtimeUi on tile 0, then AdjustBudget to Background pinned on tile 2 BEFORE RunSchedulingEpoch!
        var ranOnTiles = new HashSet<ushort>();
        comp!.SyntheticPendingSteps = 100;
        comp.OnScheduledStep = (_, tileId, _) => ranOnTiles.Add(tileId);
        mgr.Scheduler.EnqueueReady(comp);

        var bgTile2 = new BudgetSlice(1024, 1024, 65536, 4, 16, PriorityClass.Background, TilePlacement.PinTile, TileMask: 0x4UL);
        Assert.True(mgr.AdjustBudget(spawn.ControlCap, spawn.CompartmentId, bgTile2).Succeeded);

        var summary = mgr.RunSchedulingEpoch();
        Assert.Equal(0UL, summary.RealtimeUiSteps);
        Assert.Equal(100UL, summary.BackgroundSteps);
        Assert.Single(ranOnTiles);
        Assert.Contains((ushort)2, ranOnTiles);
    }

    [Fact]
    public void Defect09_CodeUpgrade_FrozenFault_MaxNodeSlots_RootFault_And_OneForOne_SecondaryActorCleanup()
    {
        var store = new InMemoryContentStore();
        var (smallHash, smallEntry, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, SmallProgram);
        var (largeHash, largeEntry, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, LargerProgram);
        var mgr = new CompartmentManager(VerifiedBootTests.CreateGenerousRootBudget(), store, chipTileCount: 2);

        // 1. TriggerFault(RootCompartmentId) refuses to destroy RootCompartment.
        Assert.Equal(CapErrorCodes.PermissionDenied, mgr.TriggerFault(0, KernelErrorCodes.QuotaExceeded, "root").ErrorCode);
        Assert.True(mgr.TryGetCompartment(0, out _));

        // 2. UpgradeCode & RollbackCode rejected on FrozenFault.
        var dbgBudget = new BudgetSlice(2048, 2048, 65536, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var dbgSpawn = mgr.SpawnCompartment(new SpawnRequest(0, smallHash, smallEntry, dbgBudget, RestartPolicy.FreezeForDebug, [], "DbgComp")).Value!;
        Assert.True(mgr.UpgradeCode(dbgSpawn.UpgradeCap, dbgSpawn.CompartmentId, largeHash, largeEntry).Succeeded);
        Assert.True(mgr.TriggerFault(dbgSpawn.CompartmentId, ErrCodes.ContractViolation, "fault").Succeeded);
        Assert.Equal(KernelErrorCodes.CompartmentFrozen, mgr.UpgradeCode(dbgSpawn.UpgradeCap, dbgSpawn.CompartmentId, smallHash, smallEntry).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentFrozen, mgr.RollbackCode(dbgSpawn.UpgradeCap, dbgSpawn.CompartmentId).ErrorCode);

        // 3. UpgradeCode to a bundle whose initial LiveSlotCount exceeds MaxNodeSlots fails QuotaExceeded cleanly!
        var tightBudget = new BudgetSlice(2048, MaxNodeSlots: 8, 65536, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var tightSpawn = mgr.SpawnCompartment(new SpawnRequest(0, smallHash, smallEntry, tightBudget, RestartPolicy.OneForOne, [], "TightComp")).Value!;
        var overSlotUpgrade = mgr.UpgradeCode(tightSpawn.UpgradeCap, tightSpawn.CompartmentId, largeHash, largeEntry);
        Assert.Equal(KernelErrorCodes.QuotaExceeded, overSlotUpgrade.ErrorCode);
        mgr.TryGetCompartment(tightSpawn.CompartmentId, out var tightComp);
        Assert.Equal(smallHash, tightComp!.CodeBundleHash);
        Assert.Equal(1u, tightComp.Revision);

        // 4. OneForOne restart terminates secondary actors and resets LocalUsedActors = 1!
        var secActor = mgr.SpawnActorInCompartment(tightSpawn.CompartmentId);
        Assert.True(secActor.Succeeded);
        Assert.Equal(2, tightComp.ActorIds.Count);
        Assert.Equal(2u, tightComp.Budget.LocalUsedActors);

        Assert.True(mgr.TriggerFault(tightSpawn.CompartmentId, KernelErrorCodes.QuotaExceeded, "restart").Succeeded);
        Assert.Single(tightComp.ActorIds);
        Assert.Equal(1u, tightComp.Budget.LocalUsedActors);
        Assert.False(mgr.Actors.IsCapabilityValid(secActor.Value, 1));
    }

    [Fact]
    public async Task Defect10_LogStream_Saturation_Reentrancy_CreateRaw_CapToken_And_Concurrency_Stress()
    {
        // 1. LogStream credit saturation (no OverflowException) & callback reentrancy (no deadlock).
        var log = new LogStream(1024);
        ulong subId = 0;
        var delivered = 0;
        subId = log.Subscribe(1, _ =>
        {
            delivered++;
            if (delivered == 1)
            {
                // Re-enter GrantCredits inside callback!
                Assert.True(log.GrantCredits(subId, uint.MaxValue));
                Assert.True(log.GrantCredits(subId, uint.MaxValue));
            }
        });
        log.Append(1, LogSeverity.Info, 1, "first");
        Assert.Equal(1, delivered);
        Assert.Equal(uint.MaxValue, log.AvailableCredits);

        // 2. Caveat.CreateRaw rejects malformed standard CaveatKind payloads.
        Assert.Throws<ArgumentException>(() => Caveat.CreateRaw((ushort)CaveatKind.NotAfter, [1, 2]));
        var validRawNotAfter = Caveat.CreateRaw((ushort)CaveatKind.NotAfter, Caveat.CreateNotAfter(999).Body.Span);
        Assert.Equal(999UL, validRawNotAfter.NotAfterTicks);

        // 3. CapToken.Verify intersects NotAfter caveat into EffectiveNotAfterTicks and enforces non-zero holder on Bearer.
        var issuer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var holder = SigningKeyPair.Generate(SigAlg.Ed25519);
        var target = FlipAddr.Derive(SigAlg.Ed25519, issuer.PublicKey.Span);
        var tok = CapToken.IssueRoot(
            issuer,
            target,
            CapPermissions.Send,
            1,
            notAfterTicks: 10_000,
            1,
            OsResourceKind.Actor,
            CapTokenFlags.Bearer,
            ContentHash.Zero,
            [Caveat.CreateNotAfter(500)]).Value!;
        var vOk = tok.Verify(new CaveatEvaluationContext(ClockTicks: 400));
        Assert.True(vOk.Succeeded);
        Assert.Equal(500UL, vOk.Value!.EffectiveNotAfterTicks);
        Assert.Equal(CapErrorCodes.Expired, tok.Verify(new CaveatEvaluationContext(ClockTicks: 501)).ErrorCode);

        // Forged Bearer link 0 with non-zero holder_pubkey_hash + link 1 signed by wrong key fails InvalidToken!
        var forgedLink0 = CapToken.CreateSignedLink(
            CapToken.ComputeHeaderSeedHash(tok.Header with { Flags = CapTokenFlags.Bearer | CapTokenFlags.Delegatable, BasePerms = CapPermissions.All }),
            CapPermissions.All,
            10_000,
            CapToken.ComputeKeyHash(holder),
            [],
            issuer);
        var forgedLink1 = CapToken.CreateSignedLink(forgedLink0.LinkHash, CapPermissions.Send, 5_000, ContentHash.Zero, [], issuer);
        var bearerWithHolderHeader = tok.Header with { Flags = CapTokenFlags.Bearer | CapTokenFlags.Delegatable, BasePerms = CapPermissions.All, LinkCount = 2 };
        var wire = CapToken.EncodeRaw(bearerWithHolderHeader, [forgedLink0, forgedLink1]);
        Assert.True(CapToken.TryDecode(wire, out var decodedForged, out _));
        Assert.Equal(CapErrorCodes.InvalidToken, decodedForged!.Verify(new CaveatEvaluationContext(ClockTicks: 100)).ErrorCode);

        // 4. Concurrent CapabilityTable stress across parent & transferred child tables sharing MaxUses(100)!
        var store = new InMemoryContentStore();
        var (codeHash, entryIdx, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, SmallProgram);
        var mgr = new CompartmentManager(VerifiedBootTests.CreateGenerousRootBudget(), store, chipTileCount: 4);
        mgr.Actors.RegisterActor(900, 0, 1);

        var pBudget = new BudgetSlice(4096, 1024, 65536, 4, 16, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var pSpawn = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, pBudget, RestartPolicy.OneForOne, [], "ConcParent", LoadIntoSimulator: false)).Value!;
        mgr.TryGetCompartment(pSpawn.CompartmentId, out var pComp);
        var rootH = pComp!.Capabilities.Insert(OsCap.FromHardware(new CapabilityToken(900, 1, CapPermissions.All)));
        var sharedH = pComp.Capabilities.Attenuate(rootH, CapPermissions.Send, [Caveat.CreateMaxUses(100)]).Value.AttenuatedHandle;

        var cBudget = new BudgetSlice(1024, 256, 4096, 1, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var cSpawn = mgr.SpawnCompartment(new SpawnRequest(pSpawn.CompartmentId, codeHash, entryIdx, cBudget, RestartPolicy.TerminateSilent, [], "ConcChild", LoadIntoSimulator: false, InitialCapHandles: [sharedH])).Value!;
        mgr.TryGetCompartment(cSpawn.CompartmentId, out var cComp);
        const uint childSharedH = 0x0001_0000u;

        var successes = 0;
        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            var c = new CaveatEvaluationContext(ClockTicks: 50);
            for (var i = 0; i < 40; i++)
            {
                var err = (worker & 1) == 0
                    ? pComp.Capabilities.Authorize(sharedH, CapPermissions.Send, c)
                    : cComp!.Capabilities.Authorize(childSharedH, CapPermissions.Send, c);
                if (err == CapErrorCodes.None)
                {
                    Interlocked.Increment(ref successes);
                }
            }
        })).ToArray();
        await Task.WhenAll(tasks);
        Assert.Equal(100, successes);

        // 5. Concurrent LogStream stress verifying exact conservation of appended == delivered + buffered + dropped.
        var stressLog = new LogStream(512);
        var stressSub = stressLog.Subscribe(20, static _ => { });
        var logTasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                stressLog.Append((ulong)((worker * 100) + i), LogSeverity.Info, (ushort)worker, "concurrent-log-entry");
                if ((i & 7) == 0)
                {
                    stressLog.GrantCredits(stressSub, 2);
                }
            }
        })).ToArray();
        await Task.WhenAll(logTasks);
        Assert.Equal(800UL, stressLog.TotalAppendedCount);
        Assert.Equal(stressLog.TotalAppendedCount, stressLog.TotalDeliveredCount + (ulong)stressLog.BufferedCount + stressLog.DroppedCount);
    }
}
