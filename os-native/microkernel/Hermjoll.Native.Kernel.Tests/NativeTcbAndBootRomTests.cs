using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using Hermjoll.Native.Microkernel;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.Native.Kernel.Tests;

public sealed class NativeTcbAndBootRomTests
{
    private static readonly Lazy<NativeBootSigningKeyPair> SharedKey = new(() => NativeBootSigningKeyPair.Generate());
    private static readonly Lazy<CompiledNativeMicrokernel> SharedImage = new(() =>
    {
        var fontAsset = Encoding.UTF8.GetBytes("HVGF-BOOT-TEST-ASSET-NOTO-SANS-0123456789");
        var assets = new[]
        {
            new HnbiAssetPayload("NotoSans-Regular.hvgf", fontAsset, ContentHash.ComputeSha256(fontAsset)),
        };
        return NativeMicrokernelCatalog.BuildBootImage(SharedKey.Value, bootRollbackEpoch: 7, assets: assets);
    });

    [Fact]
    public void TcbCoreLasm_Exports_All_Required_Symbols_With_Zero_Ambient_Cap_Literals_And_Val020_Boundary()
    {
        var bundle = NativeTcbCatalog.CoreBundle;
        var exportedNames = bundle.Container.Templates.Select(static t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var sym in NativeTcbCatalog.RequiredExportedSymbols)
        {
            Assert.Contains(sym, exportedNames);
        }

        // Critical #1: Ambient root CAP minting helpers MUST NOT exist in tcb_core.lasm!
        Assert.DoesNotContain("tcb_mint_dir_cap", exportedNames);
        Assert.DoesNotContain("tcb_mint_clock_cap", exportedNames);

        // Zero raw CAP literal nodes anywhere in tcb_core.lasm -> passes even unprivileged IsaValidator!
        foreach (var tpl in bundle.Container.Templates)
        {
            Assert.DoesNotContain(tpl.Nodes, static n => n.Kind == NodeKind.Cap);
        }

        var unprivVal = IsaValidator.Validate(
            bundle.Container,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.True(unprivVal.IsSuccess, string.Join("; ", unprivVal.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        // Test-only inline fixture verifying VAL020 boundary between privileged and unprivileged validation.
        const string capFixtureLasm = """
            entry @cap_fixture
            template @cap_fixture roots 2
              node e : ERA
              node c : CAP(target=0, gen=1, perms=63)
              wire root.0 <-> e.p
              wire c.p    <-> root.1
            end
            """;
        var fixtureAsm = LasmAssembler.Assemble(capFixtureLasm);
        Assert.True(fixtureAsm.IsSuccess);
        Assert.True(IsaValidator.Validate(
            fixtureAsm.Value!,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: true)).IsSuccess);
        var fixtureUnpriv = IsaValidator.Validate(
            fixtureAsm.Value!,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        Assert.False(fixtureUnpriv.IsSuccess);
        Assert.Contains(fixtureUnpriv.Diagnostics, static d => d.Code == "VAL020");

        // Verify source stays minimal and formally auditable per ADR-002 (~250-800 LOC).
        var nonCommentLoc = NativeTcbCatalog.TcbLasmSource
            .Split('\n')
            .Count(static line =>
            {
                var trimmed = line.AsSpan().Trim();
                return !trimmed.IsEmpty && trimmed[0] != ';';
            });
        Assert.InRange(nonCommentLoc, 250, 800);
    }

    [Fact]
    public void NativeBootRom_Boots_Verified_Hnbi_On_8x8_Bsp_ChipSimulator_With_Authoritative_ReadOnly_Buffers()
    {
        var image = SharedImage.Value;
        var anchor = SharedKey.Value.CreateTrustAnchor(lastSealedEpoch: 7);

        var config = SimulatorConfig.FromProfile(
            ChipProfileKind.DesktopNative,
            maxSteps: 500_000,
            enableSpilling: false,
            validateContainer: true,
            allowPrivilegedBootCaps: true);

        var sim = new ChipSimulator(NativeTcbCatalog.CoreBundle.Container, config);
        var bus = new PeripheralBus(sim);
        using var disk = new DiskEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, blockCount: 64);
        var entropy = new EntropyEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers);
        var crypto = new CryptoEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers);
        var display = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, sim.ClockActor);
        bus.AttachPeripheral(disk);
        bus.AttachPeripheral(entropy);
        bus.AttachPeripheral(crypto);
        bus.AttachPeripheral(display);

        var bootResult = NativeBootRom.BootOnChip(sim, bus, image.SignedHnbiImage.Span, anchor, useParallelBsp: true);
        Assert.True(bootResult.Succeeded, bootResult.ErrorReason);
        Assert.Equal(0, bootResult.ErrorCode);
        Assert.NotNull(bootResult.TcbControlActor);
        Assert.Equal(NativeBootImageCodec.HnbiMagic, bootResult.VerifiedRomMagic);
        Assert.Equal(7UL, bootResult.VerifiedTrustEpoch);
        Assert.True(bootResult.DeviceDirectoryManifestEpoch >= 5UL);
        Assert.True(bootResult.BootClockTicks >= 1000UL);
        Assert.True(bootResult.BootInteractions > 0UL);
        Assert.Equal(image.MultiBundles.Length, bootResult.RegisteredBundleIds.Count);
        Assert.Equal(64, sim.TileCount);

        // Important #5: BOTH BootRomBufferCap and BootTrustAnchorBufferCap MUST be authoritatively sealed Read-only
        // in BufferCapTable (even a forged RW BufferCap struct copy fails with PermissionDenied!).
        var forgedRomRw = bootResult.BootRomBufferCap with { Permissions = CapPermissions.Read | CapPermissions.Write };
        Assert.False(bus.Buffers.TryWriteComputeBytes(forgedRomRw, 0, "NOPE"u8, out var romWriteErr));
        Assert.Equal(HardwareErrorCodes.PermissionDenied, romWriteErr);

        var forgedTrustRw = bootResult.BootTrustAnchorBufferCap with { Permissions = CapPermissions.Read | CapPermissions.Write };
        Assert.False(bus.Buffers.TryWriteComputeBytes(forgedTrustRw, 0, "NOPE"u8, out var trustWriteErr));
        Assert.Equal(HardwareErrorCodes.PermissionDenied, trustWriteErr);
    }

    [Fact]
    public void NativeBootRom_Fails_Closed_On_All_Tamper_Rollback_Flag_And_Privilege_Violations()
    {
        var image = SharedImage.Value;
        var anchor = SharedKey.Value.CreateTrustAnchor(lastSealedEpoch: 7);

        static (ChipSimulator Sim, PeripheralBus Bus) MakeFreshChip()
        {
            var cfg = SimulatorConfig.FromProfile(ChipProfileKind.CompactTest, allowPrivilegedBootCaps: true);
            var sim = new ChipSimulator(NativeTcbCatalog.CoreBundle.Container, cfg);
            return (sim, new PeripheralBus(sim));
        }

        // 1. Tampered Ed25519 signature byte inside signed HBMF envelope.
        {
            var tampered = image.SignedHnbiImage.ToArray();
            var manifestOff = (int)BinaryPrimitives.ReadUInt64LittleEndian(tampered.AsSpan(8, 8));
            var payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(tampered.AsSpan(manifestOff, 4));
            tampered[manifestOff + NativeBootImageCodec.SignedEnvelopeHeaderSize + payloadLen] ^= 0xFF;

            var (sim, bus) = MakeFreshChip();
            var res = NativeBootRom.BootOnChip(sim, bus, tampered, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
            Assert.Empty(res.RegisteredBundleIds);
        }

        // 2. Tampered ML-DSA-65 signature byte inside signed HBMF envelope.
        {
            var tampered = image.SignedHnbiImage.ToArray();
            var manifestOff = (int)BinaryPrimitives.ReadUInt64LittleEndian(tampered.AsSpan(8, 8));
            var payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(tampered.AsSpan(manifestOff, 4));
            tampered[manifestOff + NativeBootImageCodec.SignedEnvelopeHeaderSize + payloadLen + 64 + 10] ^= 0x55;

            var (sim, bus) = MakeFreshChip();
            var res = NativeBootRom.BootOnChip(sim, bus, tampered, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 3. Wrong PQ trust anchor public key.
        {
            var rogueKey = NativeBootSigningKeyPair.Generate();
            var wrongAnchor = rogueKey.CreateTrustAnchor(lastSealedEpoch: 7);
            var (sim, bus) = MakeFreshChip();
            var res = NativeBootRom.BootOnChip(sim, bus, image.SignedHnbiImage.Span, wrongAnchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 4. Anti-rollback violation (manifest epoch 7 < trust anchor LastSealedEpoch 8).
        {
            var higherEpochAnchor = SharedKey.Value.CreateTrustAnchor(lastSealedEpoch: 8);
            var (sim, bus) = MakeFreshChip();
            var res = NativeBootRom.BootOnChip(sim, bus, image.SignedHnbiImage.Span, higherEpochAnchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
            Assert.Contains("Anti-rollback", res.ErrorReason, StringComparison.OrdinalIgnoreCase);
        }

        // 5. Unknown non-zero HNBI header flags -> fail-closed.
        {
            var badFlags = image.SignedHnbiImage.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(badFlags.AsSpan(6, 2), 0x0001);
            var (sim, bus) = MakeFreshChip();
            var res = NativeBootRom.BootOnChip(sim, bus, badFlags, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 6. Tampered bundle byte -> SHA-256 mismatch fail-closed.
        {
            var badBundle = image.SignedHnbiImage.ToArray();
            var bundle0Offset = (int)BinaryPrimitives.ReadUInt64LittleEndian(badBundle.AsSpan(64 + 32, 8));
            badBundle[bundle0Offset + 8] ^= 0x01;
            var (sim, bus) = MakeFreshChip();
            var res = NativeBootRom.BootOnChip(sim, bus, badBundle, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 7. Tampered asset byte -> SHA-256 mismatch fail-closed.
        {
            var badAsset = image.SignedHnbiImage.ToArray();
            var bundleCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(badAsset.AsSpan(52, 4));
            var assetDirOff = 64 + (bundleCount * NativeBootImageCodec.BundleDirEntrySize);
            var assetBlobOff = (int)BinaryPrimitives.ReadUInt64LittleEndian(badAsset.AsSpan(assetDirOff + 64, 8));
            badAsset[assetBlobOff] ^= 0x80;
            var (sim, bus) = MakeFreshChip();
            var res = NativeBootRom.BootOnChip(sim, bus, badAsset, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 8. Signed image whose non-TCB VerdandiService bundle attempts raw CAP construction -> IsaValidator fails closed!
        {
            const string forgedCapLasm = """
                entry @evil
                template @evil roots 2
                  node e : ERA
                  node c : CAP(target=0, gen=1, perms=63)
                  wire root.0 <-> e.p
                  wire c.p    <-> root.1
                end
                """;
            var evilAsm = LasmAssembler.Assemble(forgedCapLasm);
            Assert.True(evilAsm.IsSuccess);
            var evilBytes = LbcCodec.Encode(evilAsm.Value!).Value!;
            var evilHash = LbcCodec.ComputeContainerHash(evilBytes);

            var tcb = NativeTcbCatalog.CoreBundle;
            var bundles = new[]
            {
                new HnbiBundlePayload(HnbiBundleKind.TcbLasm, tcb.LbcBytes, tcb.ContentHash),
                new HnbiBundlePayload(HnbiBundleKind.VerdandiService, evilBytes, evilHash),
            };
            var svcBudget = new HbmfBudgetSlice(10_000, 1024, 65_536, 4, 16, 1, 0, ulong.MaxValue);
            var evilManifest = new HbmfBootManifest(
                BootRollbackEpoch: 9,
                Services: ImmutableArray.Create(new HbmfServiceEntry("EvilSvc", evilHash, svcBudget, 0, 0, 1)));
            var signedEvilImage = NativeBootImageCodec.BuildSignedBootImage(evilManifest, bundles, [], SharedKey.Value);

            var (sim, bus) = MakeFreshChip();
            var res = NativeBootRom.BootOnChip(sim, bus, signedEvilImage, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
            Assert.Contains("VAL020", res.ErrorReason, StringComparison.Ordinal);
            Assert.Empty(res.RegisteredBundleIds);
        }
    }

    [Fact]
    public void TcbControlTemplates_Authenticate_Via_Hardware_Tagged_TcbControlCap_And_Reject_Plain_U64_And_NonAdmin()
    {
        var tcb = NativeTcbCatalog.CoreBundle;
        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.CompactTest, allowPrivilegedBootCaps: false);
        var sim = new ChipSimulator(tcb.Container, cfg);
        var bus = new PeripheralBus(sim);
        var control = TcbControlEdgeActor.AttachOrGet(sim);
        var tile0 = sim.GetTile(0);

        // 1. @tcb_spawn_actor with real hardware-tagged Admin TcbControlCap registers a live actor on ChipSimulator!
        tile0.ResetTileGraph();
        var adminCap1 = control.CreateBootControlCapability(tileId: 0);
        var spawnArg = PackTuple(tile0, [adminCap1, tile0.AllocateImmU32Node(0u), tile0.AllocateImmU32Node(2u), tile0.AllocateImmU32Node(3u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_spawn_actor"), [PortValue.FromSlot(spawnArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        var spawnOk = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, spawnOk.Kind);
        var spawnedActorId = (uint)spawnOk.AsU64();
        Assert.True(control.TryGetSpawnedActor(spawnedActorId, out var spawnedRec));
        Assert.Equal((ushort)2, spawnedRec.TileId);
        Assert.Equal((byte)3, spawnedRec.RegionId);
        Assert.True(sim.Actors.TryGetActor(spawnedActorId, out var actorEntry));
        Assert.Equal(1u, actorEntry!.Generation);

        // Negative control: plain u64 (32u64 / 0x3F) MUST fail closed with ERR(ContractViolation)!
        tile0.ResetTileGraph();
        var forgedSpawnArg = PackTuple(tile0, [tile0.AllocateNum64U64Node(32UL), tile0.AllocateImmU32Node(0u), tile0.AllocateImmU32Node(2u), tile0.AllocateImmU32Node(3u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_spawn_actor"), [PortValue.FromSlot(forgedSpawnArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        var forgedSpawnOut = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Err, forgedSpawnOut.Kind);
        Assert.Equal(ErrCodes.ContractViolation, forgedSpawnOut.LabelOrCode);

        // Negative control: hardware-tagged TcbControlCap WITHOUT Admin (Send-only) MUST fail closed!
        tile0.ResetTileGraph();
        var nonAdminCap1 = control.CreateBootControlCapability(tileId: 0, permissions: CapPermissions.Send);
        var nonAdminSpawnArg = PackTuple(tile0, [nonAdminCap1, tile0.AllocateImmU32Node(0u), tile0.AllocateImmU32Node(2u), tile0.AllocateImmU32Node(3u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_spawn_actor"), [PortValue.FromSlot(nonAdminSpawnArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(SimValueKind.Err, sim.ReadRootValue(0).Kind);

        // 2. @tcb_revoke_generation bumps real hardware generation on sim.Actors; rejects plain u64 & non-Admin!
        tile0.ResetTileGraph();
        var adminCap2 = control.CreateBootControlCapability(tileId: 0);
        var revArg = PackTuple(tile0, [adminCap2, tile0.AllocateImmU32Node(spawnedActorId)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_revoke_generation"), [PortValue.FromSlot(revArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(2u, sim.ReadRootValue(0).AsU32());
        Assert.Equal(2u, actorEntry.Generation);

        tile0.ResetTileGraph();
        var forgedRevArg = PackTuple(tile0, [tile0.AllocateNum64U64Node(32UL), tile0.AllocateImmU32Node(spawnedActorId)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_revoke_generation"), [PortValue.FromSlot(forgedRevArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(SimValueKind.Err, sim.ReadRootValue(0).Kind);
        Assert.Equal(ErrCodes.ContractViolation, sim.ReadRootValue(0).LabelOrCode);

        tile0.ResetTileGraph();
        var nonAdminCap2 = control.CreateBootControlCapability(tileId: 0, permissions: CapPermissions.Send);
        var nonAdminRevArg = PackTuple(tile0, [nonAdminCap2, tile0.AllocateImmU32Node(spawnedActorId)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_revoke_generation"), [PortValue.FromSlot(nonAdminRevArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(SimValueKind.Err, sim.ReadRootValue(0).Kind);

        // 3. @tcb_freeze_resume_region genuinely freezes/resumes region 7; rejects Root region 0, plain u64, & non-Admin!
        tile0.ResetTileGraph();
        var adminCap3 = control.CreateBootControlCapability(tileId: 0);
        var freezeArg = PackTuple(tile0, [adminCap3, tile0.AllocateImmU32Node(7u), tile0.AllocateImmU32Node(1u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_freeze_resume_region"), [PortValue.FromSlot(freezeArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal((7UL << 8) | 1UL, sim.ReadRootValue(0).AsU64());
        Assert.True(control.IsRegionFrozen(7));

        tile0.ResetTileGraph();
        var adminCap3b = control.CreateBootControlCapability(tileId: 0);
        var resumeArg = PackTuple(tile0, [adminCap3b, tile0.AllocateImmU32Node(7u), tile0.AllocateImmU32Node(0u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_freeze_resume_region"), [PortValue.FromSlot(resumeArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(7UL << 8, sim.ReadRootValue(0).AsU64());
        Assert.False(control.IsRegionFrozen(7));

        tile0.ResetTileGraph();
        var adminCapRootFreeze = control.CreateBootControlCapability(tileId: 0);
        var rootFreezeArg = PackTuple(tile0, [adminCapRootFreeze, tile0.AllocateImmU32Node(0u), tile0.AllocateImmU32Node(1u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_freeze_resume_region"), [PortValue.FromSlot(rootFreezeArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(SimValueKind.Err, sim.ReadRootValue(0).Kind);

        // 4. @tcb_hot_swap flips ActiveTcbSlot 0 -> 1 iff Admin TcbControlCap & preview_ok == 1 & expected slot matches!
        tile0.ResetTileGraph();
        var adminCap4 = control.CreateBootControlCapability(tileId: 0);
        var swapArg = PackTuple(tile0, [adminCap4, tile0.AllocateImmU32Node(0u), tile0.AllocateImmU32Node(1u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_hot_swap"), [PortValue.FromSlot(swapArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal((1UL << 8) | 1UL, sim.ReadRootValue(0).AsU64());
        Assert.Equal((byte)1, control.ActiveTcbSlot);
        Assert.Equal(1u, control.HotSwapCount);

        tile0.ResetTileGraph();
        var adminCap4Bad = control.CreateBootControlCapability(tileId: 0);
        var swapNoPreview = PackTuple(tile0, [adminCap4Bad, tile0.AllocateImmU32Node(1u), tile0.AllocateImmU32Node(0u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_hot_swap"), [PortValue.FromSlot(swapNoPreview, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(SimValueKind.Err, sim.ReadRootValue(0).Kind);
        Assert.Equal((byte)1, control.ActiveTcbSlot);

        tile0.ResetTileGraph();
        var nonAdminCap4 = control.CreateBootControlCapability(tileId: 0, permissions: CapPermissions.Send);
        var nonAdminSwap = PackTuple(tile0, [nonAdminCap4, tile0.AllocateImmU32Node(1u), tile0.AllocateImmU32Node(1u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_hot_swap"), [PortValue.FromSlot(nonAdminSwap, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(SimValueKind.Err, sim.ReadRootValue(0).Kind);

        // 5. @tcb_extmem_copy and @tcb_extmem_fill_zero directly mutate BufferCapTable via EXT_MEM!
        Assert.True(bus.Buffers.TryAllocate(0, 128, CapPermissions.Read | CapPermissions.Write, 4096, out var dmaBuf, out _));
        Assert.True(bus.Buffers.TryWriteComputeBytes(dmaBuf, 0, "HERMJOLL"u8, out _));

        tile0.ResetTileGraph();
        var bufCapSlot = sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write);
        var copyArg = PackTuple(tile0, [bufCapSlot, tile0.AllocateImmU32Node(32u), tile0.AllocateImmU32Node(0u), tile0.AllocateImmU32Node(8u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_extmem_copy"), [PortValue.FromSlot(copyArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(0UL, sim.ReadRootValue(0).AsU64());

        var readBack = new byte[8];
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 32, readBack, out _));
        Assert.Equal("HERMJOLL", Encoding.UTF8.GetString(readBack));

        tile0.ResetTileGraph();
        var bufCapSlot2 = sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write);
        var zeroArg = PackTuple(tile0, [bufCapSlot2, tile0.AllocateImmU32Node(32u), tile0.AllocateImmU32Node(8u)]);
        tile0.LoadTemplateWithRoots(tcb.FindTemplateIndex("tcb_extmem_fill_zero"), [PortValue.FromSlot(zeroArg, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);
        Assert.Equal(0UL, sim.ReadRootValue(0).AsU64());

        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 32, readBack, out _));
        Assert.All(readBack, static b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void HnbiCodec_Rejects_Overflow_Overlap_Padding_Trailing_TcbService_Duplicates_And_Bad_Utf8()
    {
        var anchor = SharedKey.Value.CreateTrustAnchor(lastSealedEpoch: 0);
        var valid = SharedImage.Value.SignedHnbiImage.ToArray();

        // 1. Truncated image (< 64 bytes), bad magic, version, reserved, zero bundles.
        Assert.False(NativeBootImageCodec.VerifyAndParse(valid.AsSpan(0, 32), anchor).Succeeded);

        var badMagic = valid.ToArray();
        badMagic[0] = (byte)'X';
        Assert.False(NativeBootImageCodec.VerifyAndParse(badMagic, anchor).Succeeded);

        var badVer = valid.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(4, 2), 99);
        Assert.False(NativeBootImageCodec.VerifyAndParse(badVer, anchor).Succeeded);

        var badRes = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badRes.AsSpan(60, 4), 1);
        Assert.False(NativeBootImageCodec.VerifyAndParse(badRes, anchor).Succeeded);

        var zeroBundles = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(zeroBundles.AsSpan(52, 4), 0);
        Assert.False(NativeBootImageCodec.VerifyAndParse(zeroBundles, anchor).Succeeded);

        // 2. Critical #3: Unchecked ulong wrap-around (0xFFFF_FFFF_FFFF_FFC0 + 64 == 0) MUST return BootVerificationFailed (no exception!).
        {
            var manifestOverflow = valid.ToArray();
            BinaryPrimitives.WriteUInt64LittleEndian(manifestOverflow.AsSpan(8, 8), 0xFFFF_FFFF_FFFF_FFC0UL);
            BinaryPrimitives.WriteUInt32LittleEndian(manifestOverflow.AsSpan(16, 4), 64u);
            var res = NativeBootImageCodec.VerifyAndParse(manifestOverflow, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        {
            var bundleOverflow = valid.ToArray();
            BinaryPrimitives.WriteUInt64LittleEndian(bundleOverflow.AsSpan(64 + 32, 8), 0xFFFF_FFFF_FFFF_FFC0UL);
            BinaryPrimitives.WriteUInt32LittleEndian(bundleOverflow.AsSpan(64 + 40, 4), 64u);
            var res = NativeBootImageCodec.VerifyAndParse(bundleOverflow, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        {
            var assetOverflow = valid.ToArray();
            var bundleCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(assetOverflow.AsSpan(52, 4));
            var assetDirOff = 64 + (bundleCount * NativeBootImageCodec.BundleDirEntrySize);
            BinaryPrimitives.WriteUInt64LittleEndian(assetOverflow.AsSpan(assetDirOff + 64, 8), 0xFFFF_FFFF_FFFF_FFC0UL);
            BinaryPrimitives.WriteUInt32LittleEndian(assetOverflow.AsSpan(assetDirOff + 72, 4), 64u);
            var res = NativeBootImageCodec.VerifyAndParse(assetOverflow, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 3. Important #1: Non-zero alignment padding byte & unverified trailing bytes MUST fail closed!
        {
            var badPadding = valid.ToArray();
            // Flip last byte (trailing 64-byte alignment padding after the 42-byte font asset).
            badPadding[^1] = 0xAA;
            var res = NativeBootImageCodec.VerifyAndParse(badPadding, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        {
            var withTrailing = new byte[valid.Length + 64];
            valid.CopyTo(withTrailing, 0);
            var res = NativeBootImageCodec.VerifyAndParse(withTrailing, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 4. Important #1: Overlapping payload ranges (Bundle 1 offset aliased to Bundle 0) MUST fail closed!
        {
            var overlap = valid.ToArray();
            // Copy Bundle 0's (hash, offset, length) into Bundle 1 (keep kind = VerdandiService) to force exact overlap!
            overlap.AsSpan(64, 44).CopyTo(overlap.AsSpan(64 + NativeBootImageCodec.BundleDirEntrySize, 44));
            var res = NativeBootImageCodec.VerifyAndParse(overlap, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 5. Important #1: HBMF service pointing to Bundle 0 (TcbLasm) hash MUST fail closed!
        {
            var tcb = NativeTcbCatalog.CoreBundle;
            var bundles = new[]
            {
                new HnbiBundlePayload(HnbiBundleKind.TcbLasm, tcb.LbcBytes, tcb.ContentHash),
            };
            var svcBudget = new HbmfBudgetSlice(10_000, 1024, 65_536, 4, 16, 0, 0, ulong.MaxValue);
            var badManifest = new HbmfBootManifest(
                BootRollbackEpoch: 10,
                Services: ImmutableArray.Create(new HbmfServiceEntry("IllegalTcbSvc", tcb.ContentHash, svcBudget, 0, 0, 0)));
            var signedBad = NativeBootImageCodec.BuildSignedBootImage(badManifest, bundles, [], SharedKey.Value);
            var res = NativeBootImageCodec.VerifyAndParse(signedBad, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 6. Important #1: Duplicate AssetIds rejected!
        {
            var dupAsset = Encoding.UTF8.GetBytes("DUP-ASSET-PAYLOAD");
            var dupHash = ContentHash.ComputeSha256(dupAsset);
            var dupAssets = new[]
            {
                new HnbiAssetPayload("dup.bin", dupAsset, dupHash),
                new HnbiAssetPayload("dup.bin", dupAsset, dupHash),
            };
            var signedDup = NativeBootImageCodec.BuildSignedBootImage(
                SharedImage.Value.BootManifest,
                SharedImage.Value.MultiBundles,
                dupAssets,
                SharedKey.Value);
            var res = NativeBootImageCodec.VerifyAndParse(signedDup, anchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 7. Important #1: HBMF malformed fields, PriorityClass mismatch, duplicate service name, non-zero post-NUL, invalid UTF-8.
        var hbmf = NativeBootImageCodec.EncodeHbmfPayload(SharedImage.Value.BootManifest);
        Assert.True(NativeBootImageCodec.TryDecodeHbmfPayload(hbmf, out var decoded, out _));
        Assert.NotNull(decoded);
        Assert.Equal(SharedImage.Value.BootManifest.Services.Length, decoded!.Services.Length);

        var badHbmfMagic = hbmf.ToArray();
        badHbmfMagic[0] = (byte)'Z';
        Assert.False(NativeBootImageCodec.TryDecodeHbmfPayload(badHbmfMagic, out _, out _));

        var badHbmfFlags = hbmf.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badHbmfFlags.AsSpan(6, 2), 1);
        Assert.False(NativeBootImageCodec.TryDecodeHbmfPayload(badHbmfFlags, out _, out _));

        var badHbmfReserved = hbmf.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badHbmfReserved.AsSpan(18, 2), 1);
        Assert.False(NativeBootImageCodec.TryDecodeHbmfPayload(badHbmfReserved, out _, out _));

        // PriorityClass != InitialBudget.PriorityClass
        var mismatchPrio = hbmf.ToArray();
        mismatchPrio[20 + 109] = 2; // service 0 InitialBudget has priority 0
        Assert.False(NativeBootImageCodec.TryDecodeHbmfPayload(mismatchPrio, out _, out _));

        // Non-zero trailing byte after first NUL in fixed 32-byte UTF-8 name
        var dirtyNulName = hbmf.ToArray();
        dirtyNulName[20 + 31] = 0x42;
        Assert.False(NativeBootImageCodec.TryDecodeHbmfPayload(dirtyNulName, out _, out _));

        // Invalid UTF-8 byte sequence in service name
        var badUtf8Name = hbmf.ToArray();
        badUtf8Name[20] = 0xFF;
        badUtf8Name[21] = 0xFE;
        Assert.False(NativeBootImageCodec.TryDecodeHbmfPayload(badUtf8Name, out _, out _));

        // Duplicate service name (copy service 0 name into service 1)
        var dupSvcName = hbmf.ToArray();
        dupSvcName.AsSpan(20, 32).CopyTo(dupSvcName.AsSpan(20 + HbmfServiceEntry.ByteSize, 32));
        Assert.False(NativeBootImageCodec.TryDecodeHbmfPayload(dupSvcName, out _, out _));

        // BudgetSlice invalid priority_class (> 2) rejected.
        var badBudgetBytes = new byte[HbmfBudgetSlice.ByteSize];
        new HbmfBudgetSlice(1000, 128, 4096, 2, 8, PriorityClass: 0, TilePlacement: 0, TileMask: 1).WriteTo(badBudgetBytes);
        badBudgetBytes[28] = 9;
        Assert.False(HbmfBudgetSlice.TryReadFrom(badBudgetBytes, out _));
    }

    [Fact]
    public void TcbControlEdgeActor_Rejects_ForgedAdminChunkPayload_OverSendOnlyControlCap()
    {
        // Craft a 64-byte forged CAP payload chunk starting with
        // [ControlActorId=0xFFFF0001 | gen=1 | Send|Admin=0x0021 | CapTagBit=1 | 0..0],
        // slice it to exact 16 bytes via CHUNK.SLICE, and send it via a Send-only TcbControlCap.
        var forged64 = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(forged64.AsSpan(0, 4), TcbControlEdgeActor.ControlActorId);
        BinaryPrimitives.WriteUInt32LittleEndian(forged64.AsSpan(4, 4), 1u);
        BinaryPrimitives.WriteUInt16LittleEndian(forged64.AsSpan(8, 2), (ushort)(CapPermissions.Send | CapPermissions.Admin));
        forged64[10] = NodeSlot.CapTagBit;
        var forgedHex = Convert.ToHexStringLower(forged64);

        var attackerLasm = $$"""
            chunk @forged hex "{{forgedHex}}"
            entry @attack_send_forged

            template @attack_send_forged roots 2
              seam width=2 work=14 slots=14
              node cmd    : NUM64.U64(1)
              node arg    : NUM64.U64(4294967297)
              node raw    : CHUNK.CONST(@forged)
              node sl_rng : NUM64.U64(16)
              node sliced : CHUNK.SLICE
              node msg_in : CON
              node msg    : CON
              node send   : SEND

              wire root.0    <-> send.p
              wire raw.p     <-> sliced.p
              wire sl_rng.p  <-> sliced.a0
              wire arg.p     <-> msg_in.a0
              wire sliced.a1 <-> msg_in.a1
              wire cmd.p     <-> msg.a0
              wire msg_in.p  <-> msg.a1
              wire msg.p     <-> send.a0
              wire send.a1   <-> root.1
            end
            """;

        var asm = LasmAssembler.Assemble(attackerLasm);
        Assert.True(asm.IsSuccess, string.Join("; ", asm.Diagnostics));
        var val = IsaValidator.Validate(asm.Value!, new ValidationOptions(AllowPrivilegedCapConstruction: false));
        Assert.True(val.IsSuccess, string.Join("; ", val.Diagnostics));

        var sim = new ChipSimulator(asm.Value!, SimulatorConfig.FromProfile(ChipProfileKind.CompactTest));
        var control = TcbControlEdgeActor.AttachOrGet(sim);
        sim.RegisterCodeBundle(NativeTcbCatalog.CoreBundle.Container, allowPrivilegedCaps: false);

        var tile0 = sim.GetTile(0);
        var sendOnlyCap = control.CreateBootControlCapability(tileId: 0, permissions: CapPermissions.Send);
        tile0.LoadTemplateWithRoots(
            0u,
            [PortValue.FromSlot(sendOnlyCap, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.Run(50_000).ReachedNormalForm);

        // Reply envelope is CON(status: u32, CON(scalar, payload)); status MUST be ErrPermissionDenied (0x8200) and zero actors spawned!
        var reply = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Comb, reply.Kind);
        Assert.Equal((uint)TcbControlEdgeActor.ErrPermissionDenied, reply.Left!.AsU32());
        Assert.False(control.TryGetSpawnedActor(100_000u, out _));

        // Direct EdgeIoRequest negative control with exact 16-byte forged CAP payload & Send-only CapabilityPermissions.
        var directReply = control.HandleMessage(new Laeradr.Simulator.Observability.EdgeIoRequest(
            TcbControlEdgeActor.ControlActorId,
            0,
            1,
            0,
            (ulong)TcbControlCommand.SpawnActor,
            1UL,
            forged64.AsMemory(0, 16),
            CapPermissions.Send));
        Assert.False(directReply.Succeeded);
        Assert.Equal(TcbControlEdgeActor.ErrPermissionDenied, directReply.ErrorCode);
        Assert.False(control.TryGetSpawnedActor(100_000u, out _));
    }

    private static int PackTuple(TileEngine tile, ReadOnlySpan<int> slots)
    {
        var current = slots[^1];
        for (var i = slots.Length - 2; i >= 0; i--)
        {
            var con = tile.AllocateCombNode(0);
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux0), PortValue.FromSlot(slots[i], PortSlot.Principal));
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux1), PortValue.FromSlot(current, PortSlot.Principal));
            current = con;
        }

        return current;
    }
}
