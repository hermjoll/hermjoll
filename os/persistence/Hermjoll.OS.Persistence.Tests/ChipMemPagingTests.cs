using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Persistence.ChipMem;
using Laeradr.Isa.Model;
using Laeradr.Simulator;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Persistence.Tests;

public sealed class ChipMemPagingTests
{
    internal static RegionImage CreateTestRegionImage(
        byte regionId,
        ushort tileId = 0,
        int slotCount = 8,
        int baseSlotOffset = 0,
        string? chunkText = null)
    {
        var slots = new NodeSlot[slotCount];
        var rawBytes = MemoryMarshal.AsBytes(slots.AsSpan());
        for (var i = 0; i < slotCount; i++)
        {
            var offset = i * NodeSlot.ByteSize;
            rawBytes[offset] = (byte)NodeKind.ImmI32;
            rawBytes[offset + 1] = (byte)(regionId << 2);
            BinaryPrimitives.WriteUInt16LittleEndian(rawBytes.Slice(offset + 2, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(rawBytes.Slice(offset + 4, 4), PortValue.UnwiredRaw);
            BinaryPrimitives.WriteUInt64LittleEndian(rawBytes.Slice(offset + 8, 8), (ulong)(regionId * 1000 + i));
        }

        var chunks = chunkText is not null
            ? new (int SlotIndex, byte[] Data)[] { (baseSlotOffset, Encoding.UTF8.GetBytes(chunkText)) }
            : [];

        return new RegionImage(
            regionId,
            tileId,
            MemoryTier.TileSram,
            PlacementHint.Together,
            baseSlotOffset,
            slots,
            [(baseSlotOffset, baseSlotOffset + 1)],
            chunks,
            interactions: 42,
            residencySteps: 100,
            spillCount: 1,
            extendedRefTargets: [(baseSlotOffset, 77u)]);
    }

    [Fact]
    public void RegionImageCodec_RoundTrip_And_NegativeControls()
    {
        var original = CreateTestRegionImage(regionId: 3, tileId: 1, slotCount: 6, baseSlotOffset: 10, chunkText: "hermjoll-chunk-data");
        var encodedObj = RegionImageCodec.EncodeObject(original);

        Assert.Equal(ObjectKind.RegionImage, encodedObj.Header.Kind);
        Assert.True(RegionImageCodec.TryDecodeObject(encodedObj, out var decoded));
        Assert.Equal(original.RegionId, decoded.RegionId);
        Assert.Equal(original.SourceTileId, decoded.SourceTileId);
        Assert.Equal(original.PlacementHint, decoded.PlacementHint);
        Assert.Equal(original.BaseSlotOffset, decoded.BaseSlotOffset);
        Assert.Equal(original.SlotCount, decoded.SlotCount);
        Assert.True(original.Slots.SequenceEqual(decoded.Slots));
        Assert.True(original.ActivePairs.SequenceEqual(decoded.ActivePairs));
        Assert.Single(decoded.ChunkPayloads.ToArray());
        Assert.Equal("hermjoll-chunk-data", Encoding.UTF8.GetString(decoded.ChunkPayloads[0].Data));
        Assert.Single(decoded.ExtendedRefTargets.ToArray());
        Assert.Equal(77u, decoded.ExtendedRefTargets[0].RawTarget);
        Assert.Equal(42UL, decoded.Interactions);
        Assert.Equal(100UL, decoded.ResidencySteps);
        Assert.Equal(1UL, decoded.SpillCount);

        // Encrypted object or non-RegionImage object must fail closed.
        var (encObj, _) = ObjectEncryption.Encrypt(encodedObj);
        Assert.False(RegionImageCodec.TryDecodeObject(encObj, out _));
        Assert.False(RegionImageCodec.TryDecodeObject(HermjollObject.CreateRawLeaf([1, 2, 3]), out _));

        // Malformed payload negative controls.
        var payload = RegionImageCodec.EncodePayload(original);
        Assert.False(RegionImageCodec.TryDecodePayload(payload.AsSpan(0, 10), out _));

        var badMagic = (byte[])payload.Clone();
        badMagic[0] = (byte)'X';
        Assert.False(RegionImageCodec.TryDecodePayload(badMagic, out _));

        var badVersion = (byte[])payload.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badVersion.AsSpan(4, 2), 99);
        Assert.False(RegionImageCodec.TryDecodePayload(badVersion, out _));

        var badPlacement = (byte[])payload.Clone();
        badPlacement[7] = 250;
        Assert.False(RegionImageCodec.TryDecodePayload(badPlacement, out _));

        var badReserved = (byte[])payload.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badReserved.AsSpan(10, 2), 1);
        Assert.False(RegionImageCodec.TryDecodePayload(badReserved, out _));

        var badBaseOffset = (byte[])payload.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(badBaseOffset.AsSpan(12, 4), -5);
        Assert.False(RegionImageCodec.TryDecodePayload(badBaseOffset, out _));

        var truncated = payload[..^3];
        Assert.False(RegionImageCodec.TryDecodePayload(truncated, out _));

        var withTrailing = new byte[payload.Length + 4];
        payload.CopyTo(withTrailing, 0);
        Assert.False(RegionImageCodec.TryDecodePayload(withTrailing, out _));
    }

    [Fact]
    public async Task ChipMemPager_T0_T1_DemandPaging_HotChipPinning_And_SramPressure()
    {
        var faultInjector = new ScriptedPersistenceFaultInjector();
        var pager = new ChipMemPager(t1RamMaxBytes: 1024 * 1024, faultInjector: faultInjector);

        const ulong compId = 10;
        pager.RegisterCompartment(compId, simulator: null, maxNodeSlots: 24);

        var img0 = CreateTestRegionImage(regionId: 0, slotCount: 8, chunkText: "hot-ui");
        var img1 = CreateTestRegionImage(regionId: 1, slotCount: 8, chunkText: "cold-a");
        var img2 = CreateTestRegionImage(regionId: 2, slotCount: 8, chunkText: "cold-b");
        var img3 = CreateTestRegionImage(regionId: 3, slotCount: 8, chunkText: "incoming-c");

        var obj0 = RegionImageCodec.EncodeObject(img0);
        var obj1 = RegionImageCodec.EncodeObject(img1);
        var obj2 = RegionImageCodec.EncodeObject(img2);
        var obj3 = RegionImageCodec.EncodeObject(img3);

        Assert.True(pager.RegisterRegion(compId, 0, 0, 8, PinClass.HotChip, obj0.Hash, isResidentT0: true, liveImage: img0).Succeeded);
        Assert.True(pager.RegisterRegion(compId, 1, 0, 8, PinClass.WarmRam, obj1.Hash, isResidentT0: true, isDirty: true, liveImage: img1).Succeeded);
        Assert.True(pager.RegisterRegion(compId, 2, 0, 8, PinClass.WarmRam, obj2.Hash, isResidentT0: true, liveImage: img2).Succeeded);
        Assert.Equal(24u, pager.GetT0UsedSlots(compId));

        // Touch region 2 so region 1 is strictly the coldest unpinned region.
        Assert.True(pager.TouchRegion(compId, 2));

        // Fault in region 3 -> must spill coldest unpinned region (1), NEVER HotChip region (0)!
        var spilledIds = new List<byte>();
        var fault3 = await pager.HandleRegionFaultAsync(
            compId,
            regionId: 3,
            obj3.Hash,
            readCap: null,
            lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(img3)),
            spillEvictionSink: (_, rid, img) =>
            {
                spilledIds.Add(rid);
                return PersistenceResult.Ok<(ContentHash, ReadCap?)>((RegionImageCodec.EncodeObject(img).Hash, null));
            }).ConfigureAwait(true);

        Assert.True(fault3.Succeeded);
        Assert.Equal([1], spilledIds);
        Assert.True(pager.TryGetEntry(compId, 0, out var e0) && e0.IsResidentT0);
        Assert.True(pager.TryGetEntry(compId, 1, out var e1) && !e1.IsResidentT0);
        Assert.True(pager.TryGetEntry(compId, 2, out var e2) && e2.IsResidentT0);
        Assert.True(pager.TryGetEntry(compId, 3, out var e3) && e3.IsResidentT0);
        Assert.Equal(24u, pager.GetT0UsedSlots(compId));

        // Faulting region 1 back in hits T1 (zero lower-tier resolver call!) and spills coldest unpinned (2).
        var lowerCalled = false;
        var fault1 = await pager.HandleRegionFaultAsync(
            compId,
            regionId: 1,
            obj1.Hash,
            readCap: null,
            lowerTierResolver: (_, _, _, _, _) =>
            {
                lowerCalled = true;
                return Task.FromResult(PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.RegionFaultFailed));
            }).ConfigureAwait(true);

        Assert.True(fault1.Succeeded);
        Assert.False(lowerCalled);
        Assert.True(pager.TryGetEntry(compId, 1, out var e1After) && e1After.IsResidentT0);
        Assert.True(pager.TryGetEntry(compId, 2, out var e2After) && !e2After.IsResidentT0);

        // Apply InjectT0SramPressure(16): pin region 1 as HotChip too -> now 16/16 slots are HotChip-pinned!
        faultInjector.SetT0SramPressure(16u);
        Assert.True(pager.SetPinClass(compId, 1, PinClass.HotChip).Succeeded);

        // Faulting region 2 without forceEvictPinnedIfNeeded MUST fail StorageQuotaExceeded (never evicting HotChip!).
        var blocked = await pager.HandleRegionFaultAsync(
            compId,
            regionId: 2,
            obj2.Hash,
            readCap: null,
            lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(img2)),
            forceEvictPinnedIfNeeded: false).ConfigureAwait(true);

        // Notice region 3 is unpinned (8 slots) so spilling 3 frees 8 slots -> 24 - 8 = 16, still need 8 more, only HotChip left!
        Assert.False(blocked.Succeeded);
        Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, blocked.ErrorCode);
        Assert.True(pager.TryGetEntry(compId, 0, out var hot0) && hot0.IsResidentT0);
        Assert.True(pager.TryGetEntry(compId, 1, out var hot1) && hot1.IsResidentT0);

        // With forceEvictPinnedIfNeeded: true, coldest HotChip region (0) can be spilled explicitly.
        var forced = await pager.HandleRegionFaultAsync(
            compId,
            regionId: 2,
            obj2.Hash,
            readCap: null,
            lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(img2)),
            forceEvictPinnedIfNeeded: true).ConfigureAwait(true);

        Assert.True(forced.Succeeded);
        Assert.Equal(16u, pager.GetT0UsedSlots(compId));

        // Direct T0 hit fast path when region 2 is already resident.
        var t0Hit = await pager.HandleRegionFaultAsync(
            compId,
            regionId: 2,
            obj2.Hash,
            readCap: null,
            lowerTierResolver: (_, _, _, _, _) => throw new InvalidOperationException("Should not call lower tier on T0 hit")).ConfigureAwait(true);
        Assert.True(t0Hit.Succeeded);

        var stats = pager.QueryStats(compId);
        Assert.Equal(16UL, stats.T0ResidentSlots);
        Assert.True(stats.T0HitCount > 0);
        Assert.True(stats.T0SpillCount >= 3);
        Assert.True(stats.T0RestoreCount >= 3);
        Assert.True(stats.T1HitCount > 0);
    }

    [Fact]
    public async Task ChipMemPager_RealChipSimulator_ZeroFixup_Spill_And_Restore()
    {
        var tpl = new NetTemplate(
            "Main",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(12345)],
            [new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))],
            []);
        var container = new LaeradrContainer(1, 0, [], [tpl], [], 0);
        var sim = new ChipSimulator(container, new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ValidateContainer: false, EnableSpilling: false));
        sim.LoadEntry(tileId: 0, regionId: 1);

        var pager = new ChipMemPager();
        pager.RegisterCompartment(1, sim, maxNodeSlots: 256, defaultTileId: 0);
        var initialLiveSlots = (uint)sim.GetTile(0).LiveSlotCount;
        Assert.True(initialLiveSlots > 0);

        Assert.True(pager.RegisterRegion(1, regionId: 1, tileId: 0, slotCount: initialLiveSlots, PinClass.WarmRam, isResidentT0: true, isDirty: true).Succeeded);
        Assert.Equal(1, pager.GetDirtyRegionCount(1));
        Assert.Equal([1], pager.GetDirtyRegionIds(1));

        // Capture without evicting keeps live slots intact in T0.
        var captured = pager.CaptureRegionImageForCheckpoint(1, 1);
        Assert.True(captured.Succeeded);
        Assert.Equal((int)initialLiveSlots, sim.GetTile(0).LiveSlotCount);

        // Explicit spill removes slots from TileEngine SRAM and stores in T1.
        var spilled = pager.SpillRegionFromT0(1, 1);
        Assert.True(spilled.Succeeded);
        Assert.Equal(0, sim.GetTile(0).LiveSlotCount);
        Assert.True(pager.TryGetEntry(1, 1, out var afterSpill) && !afterSpill.IsResidentT0);

        // Transparent fault restores exact zero-fixup slots back into TileEngine!
        var restored = await pager.HandleRegionFaultAsync(
            1,
            regionId: 1,
            afterSpill!.LastCommittedHash,
            readCap: null,
            lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Fail<RegionImage>(PersistenceErrorCodes.RegionFaultFailed))).ConfigureAwait(true);

        Assert.True(restored.Succeeded);
        Assert.Equal((int)initialLiveSlots, sim.GetTile(0).LiveSlotCount);

        // Run to normal form -> produces exact original value 12345!
        var runResult = sim.Run();
        Assert.True(runResult.ReachedNormalForm);
        Assert.Equal(12345, runResult.NormalForm.AsI32());
    }

    [Fact]
    public async Task ChipMemPager_FaultStallsOnlyFaultingRegion_And_HandlesErrorBranches()
    {
        var pager = new ChipMemPager();
        pager.RegisterCompartment(5, simulator: null, maxNodeSlots: 64);

        var img0 = CreateTestRegionImage(0, slotCount: 4);
        var img1 = CreateTestRegionImage(1, slotCount: 4);
        var hash0 = RegionImageCodec.EncodeObject(img0).Hash;
        var hash1 = RegionImageCodec.EncodeObject(img1).Hash;

        var gate0 = new TaskCompletionSource<PersistenceResult<RegionImage>>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Start a stalled fault on region 0 and a second concurrent fault on the SAME region 0 (queued behind it).
        var fault0Task = pager.HandleRegionFaultAsync(
            5,
            0,
            hash0,
            readCap: null,
            lowerTierResolver: (_, _, _, _, _) => gate0.Task);

        var queuedSameRegionTask = pager.HandleRegionFaultAsync(
            5,
            0,
            hash0,
            readCap: null,
            lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(img0)));

        // Region 1 MUST complete immediately without waiting for region 0's stall!
        var fault1 = await pager.HandleRegionFaultAsync(
            5,
            1,
            hash1,
            readCap: null,
            lowerTierResolver: (_, _, _, _, _) => Task.FromResult(PersistenceResult.Ok(img1))).ConfigureAwait(true);

        Assert.True(fault1.Succeeded);
        Assert.False(fault0Task.IsCompleted);
        Assert.False(queuedSameRegionTask.IsCompleted);

        gate0.SetResult(PersistenceResult.Ok(img0));
        var fault0 = await fault0Task.ConfigureAwait(true);
        var queuedRes = await queuedSameRegionTask.ConfigureAwait(true);
        Assert.True(fault0.Succeeded);
        Assert.True(queuedRes.Succeeded);

        // Negative controls: HotChip non-forced spill fails, unregistered compartment fails, invalid pin fails.
        Assert.True(pager.SetPinClass(5, 0, PinClass.HotChip).Succeeded);
        var denySpill = pager.SpillRegionFromT0(5, 0, forceIfPinned: false);
        Assert.False(denySpill.Succeeded);
        Assert.Equal(PersistenceErrorCodes.StorageQuotaExceeded, denySpill.ErrorCode);

        Assert.True(pager.UpdateCompartmentSlotBudget(5, 128));
        Assert.False(pager.UpdateCompartmentSlotBudget(999, 128));
        Assert.False(pager.RegisterRegion(999, 0, 0, 4).Succeeded);
        Assert.False(pager.MarkDirty(999, 0));
        Assert.False(pager.TouchRegion(999, 0));
        Assert.False(pager.MarkCleanCommitted(999, 0, ContentHash.Zero, null));
        Assert.False(pager.SetPinClass(999, 0, PinClass.WarmRam).Succeeded);
        Assert.False(pager.SetPinClass(5, 0, (PinClass)99).Succeeded);
        Assert.False(pager.CaptureRegionImageForCheckpoint(999, 0).Succeeded);
        Assert.True(pager.UnregisterCompartment(5));
        Assert.Empty(pager.SnapshotCompartmentRegions(5));
        Assert.Equal(0u, pager.GetT0UsedSlots(5));

        // Null fault injector returns no-op defaults.
        Assert.False(NullPersistenceFaultInjector.Instance.InjectPowerCut(PowerCutPhase.Phase1RegionWrite));
        Assert.False(NullPersistenceFaultInjector.Instance.InjectT2BitFlip(hash0));
        Assert.Equal(50u, NullPersistenceFaultInjector.Instance.InjectT0SramPressure(50u));
    }
}
