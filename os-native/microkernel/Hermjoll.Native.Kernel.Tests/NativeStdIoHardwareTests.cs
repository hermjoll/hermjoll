using System.Buffers.Binary;
using Hermjoll.Native.Microkernel;
using Hermjoll.Native.Tcb;
using Laeradr.Isa.Asm;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.Native.Kernel.Tests;

/// <summary>
/// Zero-mock tests proving native Verdandi <c>Std.Io</c> calls execute through real
/// <c>tcb_core.lasm</c> (<c>@tcb_io_send</c>, <c>@tcb_buf_load/store_u8/u32/u64</c>, <c>@tcb_cap_attenuate</c>)
/// directly on <c>8x8</c> BSP <see cref="ChipSimulator"/> against live <see cref="PeripheralBus"/> hardware!
/// </summary>
public sealed class NativeStdIoHardwareTests
{
    private static readonly Lazy<CompiledNativeMicrokernel> KernelImage = new(() =>
        NativeMicrokernelCatalog.BuildBootImage(NativeBootSigningKeyPair.Generate(), bootRollbackEpoch: 3));

    private static uint FindTemplate(LaeradrContainer container, string name)
    {
        for (var i = 0; i < container.Templates.Length; i++)
        {
            if (string.Equals(container.Templates[i].Name, name, StringComparison.Ordinal))
            {
                return (uint)i;
            }
        }

        throw new InvalidOperationException($"Template '{name}' not found.");
    }

    private static uint FindStructTagId(LaeradrContainer container, string methodTemplateName)
    {
        var idx = FindTemplate(container, methodTemplateName);
        var tpl = container.Templates[(int)idx];
        foreach (var node in tpl.Nodes)
        {
            if (node.Kind == NodeKind.Tag)
            {
                return (uint)node.Payload;
            }
        }

        throw new InvalidOperationException($"Struct TAG node not found in template '{methodTemplateName}'.");
    }

    private static int WrapTaggedStruct(TileEngine tile, uint tagId, ReadOnlySpan<int> fieldSlots)
    {
        var payload = PackTuple(tile, fieldSlots);
        var tag = tile.AllocateTagNode(tagId);
        tile.LinkPorts(PortValue.FromSlot(tag, PortSlot.Aux0), PortValue.FromSlot(payload, PortSlot.Principal));
        return tag;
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

    [Fact]
    public void NativeVerdandi_StdIo_Queries_Live_DeviceDirectory_Clock_And_BootRom_On_8x8_Chip()
    {
        var container = KernelImage.Value.LinkedSingleContainer.Container!;
        var deviceCapTag = FindStructTagId(container, "DeviceCap__Release");
        var bufferCapTag = FindStructTagId(container, "BufferCap__Release");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 500_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);

        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 4096, out var romBuf, out _));
        Span<byte> hdr = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr, NativeBootImageCodec.HnbiMagic);
        Assert.True(bus.Buffers.TryWriteComputeBytes(romBuf, 0, hdr, out _));
        Assert.True(bus.Buffers.TrySealReadOnly(romBuf, out var sealedRomBuf, out _));

        // Build Verdandi linear structs TAG(DeviceCap, CON(raw_cap, device_kind)) & TAG(BufferCap, CON(raw_cap, byte_length)) on Tile 0.
        var tile0 = sim.GetTile(0);
        var dirRawCap = sim.CreateBootCapability(0, DeviceDirectoryEdgeActor.DirectoryActorId, CapPermissions.All);
        var dirStruct = WrapTaggedStruct(tile0, deviceCapTag, [dirRawCap, tile0.AllocateImmU32Node(0u)]);

        var clkRawCap = sim.CreateBootCapability(0, DeviceDirectoryEdgeActor.ClockActorId, CapPermissions.Send | CapPermissions.Read);
        var clkStruct = WrapTaggedStruct(tile0, deviceCapTag, [clkRawCap, tile0.AllocateImmU32Node(1u)]);

        var romRawCap = sim.CreateBufferCapability(0, sealedRomBuf.BufferId, sealedRomBuf.Generation, CapPermissions.Read);
        var romStruct = WrapTaggedStruct(tile0, bufferCapTag, [romRawCap, tile0.AllocateImmU32Node((uint)sealedRomBuf.ByteLength)]);

        var args = PackTuple(tile0, [dirStruct, clkStruct, romStruct]);
        var tplIdx = FindTemplate(container, "QueryHardwareBootState");
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64);
        Assert.True(res.ReachedNormalForm, "QueryHardwareBootState did not reach normal form.");

        var val = sim.ReadRootValue(0);
        Assert.True(val.Kind == SimValueKind.Comb, $"Expected Comb, got {val}");
        Assert.True(val.Left!.Kind == SimValueKind.U64, $"Expected U64 dirEpoch, got {val.Left} (full={val})");
        var dirEpoch = val.Left!.AsU64();
        var clockTicks = val.Right!.Left!.AsU64();
        var magic = val.Right!.Right!.AsU32();

        Assert.Equal(bus.Directory.ManifestEpoch, dirEpoch);
        Assert.Equal(1000UL, clockTicks);
        Assert.Equal(NativeBootImageCodec.HnbiMagic, magic);
    }

    [Fact]
    public void NativeVerdandi_StdIo_BufferCap_Dma_Reads_Writes_And_Enforces_ReadOnly_And_Revocation()
    {
        var container = KernelImage.Value.LinkedSingleContainer.Container!;
        var bufferCapTag = FindStructTagId(container, "BufferCap__Release");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 500_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);

        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 4096, out var dmaBuf, out _));

        // 1. Authorized RW BufferCap: store & load u8, u32, u64 via native Verdandi Std.Io -> @tcb_buf_*.
        var tile0 = sim.GetTile(0);
        var rwCap = sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write);
        var bufStruct = WrapTaggedStruct(tile0, bufferCapTag, [rwCap, tile0.AllocateImmU32Node((uint)dmaBuf.ByteLength)]);
        var args = PackTuple(tile0, [bufStruct, tile0.AllocateImmU32Node(0xABu), tile0.AllocateImmU32Node(0xCAFE_BABEu), tile0.AllocateNum64U64Node(0x0123_4567_89AB_CDEFUL)]);

        var tplIdx = FindTemplate(container, "ExerciseBufferCapDma");
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

        var res = sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64);
        Assert.True(res.ReachedNormalForm);

        var outVal = sim.ReadRootValue(0);
        Assert.True(outVal.Kind == SimValueKind.Comb, $"Expected Comb, got {outVal}");
        Assert.True(outVal.Left!.Kind == SimValueKind.U8, $"Expected U8 r8, got {outVal.Left} (full={outVal})");
        Assert.Equal((byte)0xAB, outVal.Left!.AsU8());
        Assert.Equal(0xCAFE_BABEu, outVal.Right!.Left!.AsU32());
        Assert.Equal(0x0123_4567_89AB_CDEFUL, outVal.Right!.Right!.AsU64());

        var raw = new byte[16];
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 0, raw, out _));
        Assert.Equal((byte)0xAB, raw[0]);
        Assert.Equal(0xCAFE_BABEu, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4, 4)));
        Assert.Equal(0x0123_4567_89AB_CDEFUL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(8, 8)));

        // 2. Negative control: read-only BufferCap attempting StoreU8 MUST fail closed with ERR(PermissionDenied)!
        tile0.ResetTileGraph();
        var roCap = sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read);
        var roStruct = WrapTaggedStruct(tile0, bufferCapTag, [roCap, tile0.AllocateImmU32Node((uint)dmaBuf.ByteLength)]);
        var roArgs = PackTuple(tile0, [roStruct, tile0.AllocateImmU32Node(1u), tile0.AllocateImmU32Node(2u), tile0.AllocateNum64U64Node(3u)]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(roArgs, PortSlot.Principal), PortValue.FromRoot(0)]);
        var roRes = sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64);
        Assert.True(roRes.ReachedNormalForm);
        var roOut = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Err, roOut.Kind);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, roOut.LabelOrCode);
        Assert.True(bus.Buffers.TryReadComputeBytes(dmaBuf, 0, raw, out _));
        Assert.Equal((byte)0xAB, raw[0]);

        // 3. Negative control: freed/revoked BufferCap MUST return ERR(Revoked)!
        Assert.True(bus.Buffers.TryFree(dmaBuf, 0, out _));
        tile0.ResetTileGraph();
        var staleCap = sim.CreateBufferCapability(0, dmaBuf.BufferId, dmaBuf.Generation, CapPermissions.Read | CapPermissions.Write);
        var staleStruct = WrapTaggedStruct(tile0, bufferCapTag, [staleCap, tile0.AllocateImmU32Node((uint)dmaBuf.ByteLength)]);
        var staleArgs = PackTuple(tile0, [staleStruct, tile0.AllocateImmU32Node(1u), tile0.AllocateImmU32Node(2u), tile0.AllocateNum64U64Node(3u)]);
        tile0.LoadTemplateWithRoots(tplIdx, [PortValue.FromSlot(staleArgs, PortSlot.Principal), PortValue.FromRoot(0)]);
        var staleRes = sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64);
        Assert.True(staleRes.ReachedNormalForm);
        var staleOut = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Err, staleOut.Kind);
        Assert.Equal(HardwareErrorCodes.Revoked, staleOut.LabelOrCode);
    }

    [Fact]
    public void NativeVerdandi_StdIo_Hardware_CapAttenuate_Preserves_CapTag_Enforces_Stripped_Perms_And_Rejects_Forged_Caps()
    {
        var container = KernelImage.Value.LinkedSingleContainer.Container!;
        var deviceCapTag = FindStructTagId(container, "DeviceCap__Release");

        var cfg = SimulatorConfig.FromProfile(ChipProfileKind.DesktopNative, maxSteps: 300_000, enableSpilling: false);
        var sim = new ChipSimulator(container, cfg);
        var bus = new PeripheralBus(sim);
        var tile0 = sim.GetTile(0);

        // (a) Real hardware-tagged Clock CAP (Send | Read | Attenuate) attenuated to (Send | Read = 0x09)
        //     MUST return a real hardware-tagged CAP (IsCapabilityTagged == true) with exact target/gen/perms!
        var attIdx = FindTemplate(container, "ExerciseCapAttenuation");
        var clkBootCap = sim.CreateBootCapability(
            0,
            DeviceDirectoryEdgeActor.ClockActorId,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate);
        var clkStruct = WrapTaggedStruct(tile0, deviceCapTag, [clkBootCap, tile0.AllocateImmU32Node(1u)]);
        var attArgs = PackTuple(tile0, [clkStruct, tile0.AllocateImmU32Node(0x0009u)]); // Send | Read
        tile0.LoadTemplateWithRoots(attIdx, [PortValue.FromSlot(attArgs, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64).ReachedNormalForm);

        var narrowedCapVal = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Cap, narrowedCapVal.Kind);
        Assert.True(narrowedCapVal.IsCapabilityTagged);
        var (targetId, gen, perms) = narrowedCapVal.AsCap();
        Assert.Equal(DeviceDirectoryEdgeActor.ClockActorId, targetId);
        Assert.Equal(1u, gen);
        Assert.Equal(CapPermissions.Send | CapPermissions.Read, perms);

        // (a2) Attenuating Clock CAP -> Send | Read and immediately executing a live SEND succeeds on silicon!
        tile0.ResetTileGraph();
        var sendIdx = FindTemplate(container, "ExerciseAttenuatedDeviceSend");
        var clkBootCap2 = sim.CreateBootCapability(
            0,
            DeviceDirectoryEdgeActor.ClockActorId,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate);
        var clkStruct2 = WrapTaggedStruct(tile0, deviceCapTag, [clkBootCap2, tile0.AllocateImmU32Node(1u)]);
        var sendOkArgs = PackTuple(tile0, [clkStruct2, tile0.AllocateImmU32Node(0x0009u), tile0.AllocateNum64U64Node(0UL)]);
        tile0.LoadTemplateWithRoots(sendIdx, [PortValue.FromSlot(sendOkArgs, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64).ReachedNormalForm);
        var clkReply = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.U64, clkReply.Kind);
        Assert.True(clkReply.AsU64() >= 1000UL);

        // (b1) Stripping Send (mask = 0x08 Read-only) causes subsequent live SEND to fail closed with ERR(ContractViolation)!
        tile0.ResetTileGraph();
        var clkBootCap3 = sim.CreateBootCapability(
            0,
            DeviceDirectoryEdgeActor.ClockActorId,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate);
        var clkStruct3 = WrapTaggedStruct(tile0, deviceCapTag, [clkBootCap3, tile0.AllocateImmU32Node(1u)]);
        var noSendArgs = PackTuple(tile0, [clkStruct3, tile0.AllocateImmU32Node(0x0008u), tile0.AllocateNum64U64Node(0UL)]);
        tile0.LoadTemplateWithRoots(sendIdx, [PortValue.FromSlot(noSendArgs, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64).ReachedNormalForm);
        var noSendOut = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Err, noSendOut.Kind);
        Assert.Equal(ErrCodes.ContractViolation, noSendOut.LabelOrCode);

        // (b2) Stripping Read on DeviceDirectory CAP (Send-only) causes ListDevices on PeripheralBus to fail closed with PermissionDenied,
        //      AND stripping Read on a BufferCap via @tcb_cap_attenuate causes live EXT_MEM.LOAD_U32 to fail closed!
        tile0.ResetTileGraph();
        var dirBootCap = sim.CreateBootCapability(
            0,
            DeviceDirectoryEdgeActor.DirectoryActorId,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate);
        var dirStruct = WrapTaggedStruct(tile0, deviceCapTag, [dirBootCap, tile0.AllocateImmU32Node(0u)]);
        var dirNoReadArgs = PackTuple(tile0, [dirStruct, tile0.AllocateImmU32Node(0x0001u)]); // Send only, Read stripped!
        tile0.LoadTemplateWithRoots(attIdx, [PortValue.FromSlot(dirNoReadArgs, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64).ReachedNormalForm);
        var dirSendOnlyVal = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Cap, dirSendOnlyVal.Kind);
        Assert.True(dirSendOnlyVal.IsCapabilityTagged);
        var (dirId, dirGen, dirPerms) = dirSendOnlyVal.AsCap();
        Assert.Equal(CapPermissions.Send, dirPerms);
        var dirToken = new CapabilityToken(dirId, dirGen, dirPerms, IsCapabilityTagged: true);
        var listResp = bus.Send(dirToken, PeripheralCommandIds.ListDevices, argument: 0);
        Assert.False(listResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, listResp.ErrorCode);

        // BufferCap Read stripped via @tcb_cap_attenuate -> live EXT_MEM.LOAD_U32 fails with ERR(PermissionDenied)!
        Assert.True(bus.Buffers.TryAllocate(0, 64, CapPermissions.Read | CapPermissions.Write, 4096, out var buf, out _));
        tile0.ResetTileGraph();
        var bufBootCap = sim.CreateBufferCapability(0, buf.BufferId, buf.Generation, CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate);
        var bufAttArgs = PackTuple(tile0, [bufBootCap, tile0.AllocateImmU32Node((uint)CapPermissions.Write)]); // strip Read!
        tile0.LoadTemplateWithRoots(FindTemplate(container, "tcb_cap_attenuate"), [PortValue.FromSlot(bufAttArgs, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64).ReachedNormalForm);
        var writeOnlyBufCap = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Cap, writeOnlyBufCap.Kind);
        Assert.True(writeOnlyBufCap.IsCapabilityTagged);
        Assert.Equal(CapPermissions.Write, writeOnlyBufCap.AsCap().Permissions);

        tile0.ResetTileGraph();
        var woBufSlot = sim.CreateBufferCapability(0, buf.BufferId, buf.Generation, writeOnlyBufCap.AsCap().Permissions);
        var loadArgs = PackTuple(tile0, [woBufSlot, tile0.AllocateImmU32Node(0u)]);
        tile0.LoadTemplateWithRoots(FindTemplate(container, "tcb_buf_load_u32"), [PortValue.FromSlot(loadArgs, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64).ReachedNormalForm);
        var woLoadOut = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Err, woLoadOut.Kind);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, woLoadOut.LabelOrCode);

        // (c) Re-attenuating after stripping Attenuate (0x04) MUST fail closed with ERR(Revoked)!
        tile0.ResetTileGraph();
        var dblIdx = FindTemplate(container, "ExerciseDoubleAttenuate");
        var clkBootCap4 = sim.CreateBootCapability(
            0,
            DeviceDirectoryEdgeActor.ClockActorId,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate);
        var clkStruct4 = WrapTaggedStruct(tile0, deviceCapTag, [clkBootCap4, tile0.AllocateImmU32Node(1u)]);
        var dblArgs = PackTuple(tile0, [clkStruct4, tile0.AllocateImmU32Node(0x0009u), tile0.AllocateImmU32Node(0x0001u)]);
        tile0.LoadTemplateWithRoots(dblIdx, [PortValue.FromSlot(dblArgs, PortSlot.Principal), PortValue.FromRoot(0)]);
        Assert.True(sim.RunParallel(maxSteps: 100_000, epochBatchSize: 64).ReachedNormalForm);
        var dblOut = sim.ReadRootValue(0);
        Assert.Equal(SimValueKind.Err, dblOut.Kind);
        Assert.Equal(ErrCodes.Revoked, dblOut.LabelOrCode);

        // (d) Passing an untagged/forged NodeKind.Cap (IsCapabilityTagged == false) MUST fail closed with ERR(ContractViolation)!
        const string untaggedCapLasm = """
            entry @try_forge
            template @try_forge roots 2
              node e      : ERA
              node forged : CAP(target=1, gen=1, perms=63)
              node mask   : IMM_U32(9)
              node narrow : OP_BIT.AND
              wire root.0    <-> e.p
              wire forged.p  <-> narrow.p
              wire mask.p    <-> narrow.a0
              wire narrow.a1 <-> root.1
            end
            """;
        var forgedAsm = LasmAssembler.Assemble(untaggedCapLasm);
        Assert.True(forgedAsm.IsSuccess);
        // Simulate unprivileged silicon (allowPrivilegedBootCaps: false -> CAP literal loads WITHOUT CapTagBit!).
        var unprivCfg = SimulatorConfig.FromProfile(
            ChipProfileKind.CompactTest,
            validateContainer: false,
            allowPrivilegedBootCaps: false);
        var forgedSim = new ChipSimulator(forgedAsm.Value!, unprivCfg);
        forgedSim.LoadEntry();
        Assert.True(forgedSim.Run(50_000).ReachedNormalForm);
        var forgedOut = forgedSim.ReadRootValue(1);
        Assert.Equal(SimValueKind.Err, forgedOut.Kind);
        Assert.Equal(ErrCodes.ContractViolation, forgedOut.LabelOrCode);
    }
}
