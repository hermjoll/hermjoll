using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;
using Verdandi.Compiler;
using Xunit;

namespace Hermjoll.OS.Microkernel.Tests;

public sealed class VerifiedBootTests
{
    internal static (ContentHash Hash, uint EntryTemplateIndex, HermjollObject Bundle) CompileAndStoreServiceBundle(
        IContentStore store,
        string source)
    {
        var compiled = VerdandiCompiler.Compile(source);
        Assert.False(compiled.HasErrors, string.Join("; ", compiled.Diagnostics.Select(static d => d.Message)));
        var bundle = HermjollObject.CreateCodeBundle([], compiled.LbcBytes.Span);
        store.Put(bundle);
        return (bundle.Hash, compiled.Container!.EntryTemplateIndex ?? 0u, bundle);
    }

    internal static BudgetSlice CreateGenerousRootBudget() => new(
        StepsPerEpoch: 100_000,
        MaxNodeSlots: 65_536,
        MaxBufferBytes: 16 * 1024 * 1024,
        MaxActors: 512,
        MaxMailboxMsgs: 256,
        PriorityClass: PriorityClass.RealtimeUi,
        TilePlacement: TilePlacement.AutoSpread,
        TileMask: 0);

    private static (ChipSimulator Sim, PeripheralBus Bus) CreateBoardWithPeripherals()
    {
        var empty = new LaeradrContainer(1, 0, [], [], [], null);
        var sim = new ChipSimulator(empty, new SimulatorConfig(MeshWidth: 2, MeshHeight: 2, ValidateContainer: false));
        var bus = new PeripheralBus(sim);

        bus.AttachPeripheral(new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, sim.ClockActor));
        bus.AttachPeripheral(new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), sim.ClockActor));
        bus.AttachPeripheral(new PointerEdgeActor(bus.Directory.AllocatePeripheralActorId(), sim.ClockActor));
        bus.AttachPeripheral(new ImuEdgeActor(bus.Directory.AllocatePeripheralActorId(), sim.ClockActor));
        bus.AttachPeripheral(new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), 0x02_00_00_00_00_01UL, bus.Buffers, sim.ClockActor, new VirtualSwitchBackend()));

        return (sim, bus);
    }

    [Fact]
    public void BootManifest_HBMF_Binary_RoundTrip_And_Malformed_Negative_Controls()
    {
        var codeHash = ContentHash.ComputeSha256("dummy-code"u8);
        var budget = new BudgetSlice(4096, 1024, 65536, 8, 32, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var manifest = new BootManifest(
            BootManifest.CurrentVersion,
            Flags: 0,
            BootRollbackEpoch: 42,
            [
                new BootServiceEntry(
                    KernelBoot.PersistenceManagerServiceName,
                    codeHash,
                    budget,
                    BootDeviceGrants.Clock | BootDeviceGrants.LocalStorage,
                    RestartPolicy.OneForOne,
                    PriorityClass.Interactive),
            ]);

        var encoded = manifest.EncodePayload();
        Assert.True(BootManifest.TryDecodePayload(encoded, out var decoded, out var err));
        Assert.Equal(KernelErrorCodes.None, err);
        Assert.Equal(42UL, decoded!.BootRollbackEpoch);
        Assert.Single(decoded.Entries);
        Assert.Equal(KernelBoot.PersistenceManagerServiceName, decoded.Entries[0].ServiceName);
        Assert.Equal(codeHash, decoded.Entries[0].CodeBundleHash);

        // Negative controls: bad magic, wrong version, non-zero flags, non-zero reserved, 0 services, truncated.
        var badMagic = (byte[])encoded.Clone();
        badMagic[0] = (byte)'X';
        Assert.False(BootManifest.TryDecodePayload(badMagic, out _, out var magicErr));
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, magicErr);

        var badVersion = (byte[])encoded.Clone();
        badVersion[4] = 2;
        Assert.False(BootManifest.TryDecodePayload(badVersion, out _, out _));

        var badFlags = (byte[])encoded.Clone();
        badFlags[6] = 1;
        Assert.False(BootManifest.TryDecodePayload(badFlags, out _, out _));

        var badReserved = (byte[])encoded.Clone();
        badReserved[18] = 1;
        Assert.False(BootManifest.TryDecodePayload(badReserved, out _, out _));

        var zeroServices = (byte[])encoded.Clone();
        zeroServices[16] = 0;
        Assert.False(BootManifest.TryDecodePayload(zeroServices, out _, out _));

        Assert.False(BootManifest.TryDecodePayload(encoded.AsSpan(0, 10), out _, out _));
    }

    [Fact]
    public void Verified_5Stage_Boot_Spawns_Core_Services_With_Strictly_Attenuated_Caps()
    {
        const string serviceCode = """
            func Main yields i32
                ret 10 + 32
            end
            """;

        var (_, bus) = CreateBoardWithPeripherals();
        var store = new InMemoryContentStore();
        var (codeHash, _, _) = CompileAndStoreServiceBundle(store, serviceCode);
        var rootKey = SigningKeyPair.Generate(SigAlg.HybridEd25519MlDsa65);
        var anchor = new BootTrustAnchor(rootKey);

        var svcBudget = new BudgetSlice(2048, 2048, 256 * 1024, 8, 32, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var uiBudget = new BudgetSlice(4096, 4096, 1024 * 1024, 16, 64, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);

        var manifest = new BootManifest(
            BootManifest.CurrentVersion,
            Flags: 0,
            BootRollbackEpoch: 7,
            [
                new BootServiceEntry(KernelBoot.PersistenceManagerServiceName, codeHash, svcBudget, BootDeviceGrants.Clock | BootDeviceGrants.LocalStorage, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.FlipRouterServiceName, codeHash, svcBudget, BootDeviceGrants.Clock | BootDeviceGrants.NetworkInterface, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.IdentityServiceName, codeHash, svcBudget, BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.PaymentServiceName, codeHash, svcBudget, BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.Interactive),
                new BootServiceEntry(KernelBoot.WorkspaceCompositorServiceName, codeHash, uiBudget, BootDeviceGrants.Display | BootDeviceGrants.Keyboard | BootDeviceGrants.Pointer | BootDeviceGrants.Imu, RestartPolicy.OneForOne, PriorityClass.RealtimeUi),
            ]);

        var signedRoot = manifest.SignAndStore(rootKey, store, seqEpoch: 1, clockTicks: 1_000);

        var bootRes = KernelBoot.Boot(
            bus,
            store,
            signedRoot.Hash,
            anchor,
            CreateGenerousRootBudget(),
            lastSealedRollbackEpoch: 5,
            chipTileCount: 4);

        Assert.True(bootRes.Succeeded);
        var boot = bootRes.Value!;
        Assert.Equal(7UL, boot.SealedRollbackEpoch);
        Assert.Equal(5, boot.Services.Count);
        Assert.True(boot.DirectorySubscriptionId > 0);
        Assert.True(boot.HardwareManifest.Devices.Count >= 6);

        // Verify EVERY user-space service holds strictly attenuated capabilities:
        // NO Admin permission, and ZERO DeviceDirectory caps!
        foreach (var (name, spawn) in boot.Services)
        {
            Assert.True(boot.CompartmentManager.TryGetCompartment(spawn.CompartmentId, out var comp));
            var inventory = comp!.InspectPort.ReadCapabilityInventory();
            Assert.NotEmpty(inventory);
            foreach (var desc in inventory)
            {
                Assert.Equal(CapPermissions.None, desc.EffectivePerms & CapPermissions.Admin);
                Assert.NotEqual("DeviceDirectory", desc.DisplayLabel);
            }

            if (name == KernelBoot.WorkspaceCompositorServiceName)
            {
                Assert.Contains(inventory, static d => d.ResourceKind == OsResourceKind.DisplaySurface);
                Assert.Contains(inventory, static d => d.DisplayLabel == "Keyboard");
                Assert.Contains(inventory, static d => d.DisplayLabel == "Pointer");
                Assert.Contains(inventory, static d => d.DisplayLabel == "IMU");
            }
            else if (name == KernelBoot.FlipRouterServiceName)
            {
                Assert.Contains(inventory, static d => d.DisplayLabel == "NIC");
                Assert.Contains(inventory, static d => d.DisplayLabel == "CacheDaemon");
            }
        }

        // KernelBoot retains exclusive DeviceDirectory ReclaimAndReset authority for crash recovery.
        var displayDev = boot.HardwareManifest.Devices.First(static d => d.DeviceKind == DeviceKind.Display);
        var reclaim = boot.ReclaimAndResetDevice(displayDev.DeviceId);
        Assert.True(reclaim.Succeeded);
        Assert.Equal(displayDev.ActorId, reclaim.Value.TargetActorId);
    }

    [Fact]
    public void Verified_Boot_Fails_Closed_On_Tamper_Rollback_UntrustedKey_And_InvalidLbc()
    {
        const string validSrc = """
            func Main yields i32
                ret 7
            end
            """;

        var store = new InMemoryContentStore();
        var (validHash, _, _) = CompileAndStoreServiceBundle(store, validSrc);
        var rootKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var untrustedKey = SigningKeyPair.Generate(SigAlg.Ed25519);
        var anchor = new BootTrustAnchor(rootKey);
        var svcBudget = new BudgetSlice(2048, 2048, 256 * 1024, 8, 32, PriorityClass.Interactive, TilePlacement.AutoSpread);

        var manifest = new BootManifest(
            BootManifest.CurrentVersion,
            0,
            BootRollbackEpoch: 10,
            [new BootServiceEntry("SvcA", validHash, svcBudget, BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.Interactive)]);
        var signedRoot = manifest.SignAndStore(rootKey, store);

        // 1. 1-byte tamper in BootManifest via InjectBootTamper -> BootVerificationFailed, 0 services spawned.
        {
            var (_, bus) = CreateBoardWithPeripherals();
            var injector = new ScriptedKernelFaultInjector { TamperBootManifest = true };
            var res = KernelBoot.Boot(bus, store, signedRoot.Hash, anchor, CreateGenerousRootBudget(), faultInjector: injector);
            Assert.False(res.Succeeded);
            Assert.Equal(KernelErrorCodes.BootVerificationFailed, res.ErrorCode);
            Assert.Null(res.Value);
        }

        // 2. 1-byte tamper in CodeBundle via InjectBootTamper -> BootVerificationFailed.
        {
            var (_, bus) = CreateBoardWithPeripherals();
            var injector = new ScriptedKernelFaultInjector { TamperCodeBundle = true };
            var res = KernelBoot.Boot(bus, store, signedRoot.Hash, anchor, CreateGenerousRootBudget(), faultInjector: injector);
            Assert.False(res.Succeeded);
            Assert.Equal(KernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 3. Anti-rollback downgrade (manifest epoch 10 < lastSealed 11) -> BootVerificationFailed.
        {
            var (_, bus) = CreateBoardWithPeripherals();
            var res = KernelBoot.Boot(bus, store, signedRoot.Hash, anchor, CreateGenerousRootBudget(), lastSealedRollbackEpoch: 11);
            Assert.False(res.Succeeded);
            Assert.Equal(KernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 4. Signed by untrusted key -> BootVerificationFailed.
        {
            var (_, bus) = CreateBoardWithPeripherals();
            var rogueRoot = manifest.SignAndStore(untrustedKey, store);
            var res = KernelBoot.Boot(bus, store, rogueRoot.Hash, anchor, CreateGenerousRootBudget());
            Assert.False(res.Succeeded);
            Assert.Equal(KernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 5. CodeBundle containing forged raw NodeKind.Cap (rejected by IsaValidator) -> BootVerificationFailed.
        {
            var (_, bus) = CreateBoardWithPeripherals();
            var forgedTemplate = new NetTemplate(
                "ForgedCap",
                ContentHash.Zero,
                RootPortCount: 1,
                SeamMetadata.Default,
                [NodeDescriptor.Cap(0, 1, (ushort)CapPermissions.All)],
                [new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))],
                []);
            var badContainer = new LaeradrContainer(1, 0, [], [forgedTemplate], [], 0);
            var badLbc = LbcCodec.Encode(badContainer).Value!;
            var badBundle = HermjollObject.CreateCodeBundle([], badLbc);
            store.Put(badBundle);

            var badManifest = new BootManifest(
                BootManifest.CurrentVersion,
                0,
                BootRollbackEpoch: 12,
                [new BootServiceEntry("EvilSvc", badBundle.Hash, svcBudget, BootDeviceGrants.None, RestartPolicy.Escalate, PriorityClass.Background)]);
            var badRoot = badManifest.SignAndStore(rootKey, store);
            var res = KernelBoot.Boot(bus, store, badRoot.Hash, anchor, CreateGenerousRootBudget());
            Assert.False(res.Succeeded);
            Assert.Equal(KernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }
    }
}
