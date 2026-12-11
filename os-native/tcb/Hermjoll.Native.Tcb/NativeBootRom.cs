using System.Collections.Immutable;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;

namespace Hermjoll.Native.Tcb;

/// <summary>
/// Telemetry returned by hardware Boot ROM reset + <c>@tcb_boot</c> reduction on Tile <c>(0, 0)</c>.
/// </summary>
public sealed record NativeBootResult(
    bool Succeeded,
    ushort ErrorCode,
    string? ErrorReason,
    ParsedHnbiImage? VerifiedImage,
    ImmutableDictionary<ContentHash, ushort> RegisteredBundleIds,
    BufferCap BootRomBufferCap,
    BufferCap BootTrustAnchorBufferCap,
    TcbControlEdgeActor? TcbControlActor,
    ulong DeviceDirectoryManifestEpoch,
    ulong BootClockTicks,
    uint VerifiedRomMagic,
    ulong VerifiedTrustEpoch,
    ulong BootInteractions)
{
    public static NativeBootResult Fail(string reason) => new(
        Succeeded: false,
        ErrorCode: NativeKernelErrorCodes.BootVerificationFailed,
        ErrorReason: reason,
        VerifiedImage: null,
        RegisteredBundleIds: ImmutableDictionary<ContentHash, ushort>.Empty,
        BootRomBufferCap: default,
        BootTrustAnchorBufferCap: default,
        TcbControlActor: null,
        DeviceDirectoryManifestEpoch: 0,
        BootClockTicks: 0,
        VerifiedRomMagic: 0,
        VerifiedTrustEpoch: 0,
        BootInteractions: 0);
}

/// <summary>
/// Simulated silicon Boot ROM reset loader (SPEC-OS-NATIVE-BOOT Section 2.2).
/// Performs fail-closed verification of <c>"HNBI"</c>/<c>"HBMF"</c>, PQ signatures, anti-rollback epoch,
/// and <see cref="IsaValidator"/> privilege boundaries (TCB privileged vs. all Verdandi bundles unprivileged),
/// loads read-only <see cref="BufferCap"/>s for the boot image and trust anchor, registers verified bundles
/// in <see cref="ChipSimulator.Bundles"/>, and executes raw <c>.lasm</c> <c>@tcb_boot</c> on Tile <c>(0, 0)</c>.
/// Zero ambient fallback to unsigned execution.
/// </summary>
public static class NativeBootRom
{
    public const uint BootRomOwnerActorId = 0;

    public static NativeBootResult BootOnChip(
        ChipSimulator simulator,
        PeripheralBus peripheralBus,
        ReadOnlySpan<byte> hnbiBytes,
        NativeBootTrustAnchor trustAnchor,
        bool useParallelBsp = true,
        long maxBootSteps = 100_000)
    {
        ArgumentNullException.ThrowIfNull(simulator);
        ArgumentNullException.ThrowIfNull(peripheralBus);
        ArgumentNullException.ThrowIfNull(trustAnchor);

        // 1. Fail-closed verification of HNBI framing, SHA-256 hashes, anti-rollback epoch, and Hybrid Ed25519 + ML-DSA-65 signature.
        var verified = NativeBootImageCodec.VerifyAndParse(hnbiBytes, trustAnchor);
        if (!verified.Succeeded || verified.Image is null)
        {
            return NativeBootResult.Fail(verified.ErrorReason ?? "HNBI verification failed.");
        }

        var image = verified.Image;

        // 2. Decode & strictly validate EVERY bundle BEFORE registering anything on the chip (atomic fail-closed).
        var decodedBundles = new (HnbiBundlePayload Payload, LaeradrContainer Container, bool Privileged)[image.Bundles.Length];
        for (var i = 0; i < image.Bundles.Length; i++)
        {
            var payload = image.Bundles[i];
            var decoded = LbcCodec.Decode(payload.LbcBytes.Span);
            if (!decoded.IsSuccess || decoded.Value is null)
            {
                var summary = string.Join("; ", decoded.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
                return NativeBootResult.Fail($"Bundle {i} failed .lbc decode: {summary}");
            }

            var isPrivilegedTcb = i == 0 && payload.Kind == HnbiBundleKind.TcbLasm;
            var val = IsaValidator.Validate(
                decoded.Value,
                new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: isPrivilegedTcb));
            if (!val.IsSuccess)
            {
                var summary = string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
                return NativeBootResult.Fail(
                    $"Bundle {i} (kind={payload.Kind}, privileged={isPrivilegedTcb}) rejected by IsaValidator: {summary}");
            }

            decodedBundles[i] = (payload, decoded.Value, isPrivilegedTcb);
        }

        var tcbContainer = decodedBundles[0].Container;
        var bootTemplateIndex = FindTemplateIndexOrNull(tcbContainer, "tcb_boot");
        if (bootTemplateIndex is null)
        {
            return NativeBootResult.Fail("TCB bundle does not export required '@tcb_boot' reset entrypoint.");
        }

        // 3. Allocate & authoritatively seal read-only BootRomBufferCap & BootTrustAnchorBufferCap in BufferCapTable.
        if (!AllocateReadOnlyBootBuffer(peripheralBus.Buffers, hnbiBytes, out var romBufCap, out var romErr))
        {
            return NativeBootResult.Fail($"Failed to allocate BootRomBufferCap (err=0x{romErr:X4}).");
        }

        var trustBytes = trustAnchor.EncodeForBootBuffer();
        if (!AllocateReadOnlyBootBuffer(peripheralBus.Buffers, trustBytes, out var trustBufCap, out var trustErr))
        {
            _ = peripheralBus.Buffers.TryFree(romBufCap, BootRomOwnerActorId, out _);
            return NativeBootResult.Fail($"Failed to allocate BootTrustAnchorBufferCap (err=0x{trustErr:X4}).");
        }

        // 4. Register dedicated TcbControlEdgeActor & all verified bundles in ChipSimulator.Bundles.
        var tcbControlActor = TcbControlEdgeActor.AttachOrGet(simulator, edgeTileId: 0);
        var bundleIds = ImmutableDictionary.CreateBuilder<ContentHash, ushort>();
        for (var i = 0; i < decodedBundles.Length; i++)
        {
            var (payload, container, privileged) = decodedBundles[i];
            var id = simulator.RegisterCodeBundle(payload.ContentHash, container, allowPrivilegedCaps: privileged);
            bundleIds[payload.ContentHash] = id;
        }

        // 5. Instantiate @tcb_boot on Tile (0, 0) passing the 4 hardware-tagged CAPs (DeviceDirectory, Clock, BootRomBuf, TrustAnchorBuf).
        var tile0 = simulator.GetTile(0);
        tile0.ResetTileGraph();

        var dirCapSlot = simulator.CreateBootCapability(
            tileId: 0,
            targetActorId: DeviceDirectoryEdgeActor.DirectoryActorId,
            permissions: CapPermissions.All,
            regionId: 0);
        var clkCapSlot = simulator.CreateBootCapability(
            tileId: 0,
            targetActorId: DeviceDirectoryEdgeActor.ClockActorId,
            permissions: CapPermissions.Send | CapPermissions.Read | CapPermissions.Admin | CapPermissions.Attenuate,
            regionId: 0);
        var romCapSlot = simulator.CreateBufferCapability(
            tileId: 0,
            bufferId: romBufCap.BufferId,
            generation: romBufCap.Generation,
            permissions: CapPermissions.Read,
            regionId: 0);
        var trustCapSlot = simulator.CreateBufferCapability(
            tileId: 0,
            bufferId: trustBufCap.BufferId,
            generation: trustBufCap.Generation,
            permissions: CapPermissions.Read,
            regionId: 0);

        Span<PortValue> bootRoots =
        [
            PortValue.FromSlot(dirCapSlot, PortSlot.Principal),
            PortValue.FromSlot(clkCapSlot, PortSlot.Principal),
            PortValue.FromSlot(romCapSlot, PortSlot.Principal),
            PortValue.FromSlot(trustCapSlot, PortSlot.Principal),
            PortValue.FromRoot(0),
        ];

        var tcbBundleId = bundleIds[image.TcbBundleHash];
        tile0.LoadBundleTemplate(tcbBundleId, bootTemplateIndex.Value, bootRoots, regionId: 0);

        // 6. Execute @tcb_boot directly on simulated silicon!
        var simResult = useParallelBsp
            ? simulator.RunParallel(maxSteps: maxBootSteps, epochBatchSize: 64)
            : simulator.Run((ulong)maxBootSteps);

        if (!simResult.ReachedNormalForm)
        {
            return NativeBootResult.Fail("@tcb_boot did not reach normal form within boot step budget.");
        }

        var rootVal = simulator.ReadRootValue(0, tileId: 0);
        if (rootVal.Kind != SimValueKind.Comb
            || rootVal.Left is null
            || rootVal.Right is not { Kind: SimValueKind.Comb, Left: not null, Right: { Kind: SimValueKind.Comb, Left: not null, Right: not null } })
        {
            return NativeBootResult.Fail($"@tcb_boot failed hardware boot check (result={rootVal}).");
        }

        var dirVal = rootVal.Left;
        var clkVal = rootVal.Right.Left;
        var magicVal = rootVal.Right.Right.Left;
        var trustVal = rootVal.Right.Right.Right;

        if (dirVal.Kind != SimValueKind.U64
            || clkVal.Kind != SimValueKind.U64
            || magicVal.Kind != SimValueKind.U32
            || trustVal.Kind != SimValueKind.U64)
        {
            return NativeBootResult.Fail(
                $"@tcb_boot hardware check returned unexpected value kinds (dir={dirVal.Kind}, clk={clkVal.Kind}, magic={magicVal.Kind}, trust={trustVal.Kind}).");
        }

        var dirEpoch = dirVal.AsU64();
        var clkTicks = clkVal.AsU64();
        var romMagic = magicVal.AsU32();
        var trustEpoch = trustVal.AsU64();

        if (romMagic != NativeBootImageCodec.HnbiMagic)
        {
            return NativeBootResult.Fail($"@tcb_boot observed unexpected ROM magic 0x{romMagic:X8}.");
        }

        if (trustEpoch != trustAnchor.LastSealedEpoch)
        {
            return NativeBootResult.Fail($"@tcb_boot observed trust anchor epoch {trustEpoch}, expected {trustAnchor.LastSealedEpoch}.");
        }

        return new NativeBootResult(
            Succeeded: true,
            ErrorCode: 0,
            ErrorReason: null,
            VerifiedImage: image,
            RegisteredBundleIds: bundleIds.ToImmutable(),
            BootRomBufferCap: romBufCap,
            BootTrustAnchorBufferCap: trustBufCap,
            TcbControlActor: tcbControlActor,
            DeviceDirectoryManifestEpoch: dirEpoch,
            BootClockTicks: clkTicks,
            VerifiedRomMagic: romMagic,
            VerifiedTrustEpoch: trustEpoch,
            BootInteractions: simResult.TotalInteractions);
    }

    private static bool AllocateReadOnlyBootBuffer(
        BufferCapTable buffers,
        ReadOnlySpan<byte> data,
        out BufferCap readOnlyCap,
        out ushort errorCode)
    {
        if (!buffers.TryAllocate(
            BootRomOwnerActorId,
            (ulong)Math.Max(data.Length, 64),
            CapPermissions.Read | CapPermissions.Write,
            maxDeviceBytes: 64UL * 1024 * 1024,
            out var rwCap,
            out errorCode))
        {
            readOnlyCap = default;
            return false;
        }

        if (!buffers.TryWriteComputeBytes(rwCap, 0, data, out errorCode))
        {
            _ = buffers.TryFree(rwCap, BootRomOwnerActorId, out _);
            readOnlyCap = default;
            return false;
        }

        // Authoritatively seal the buffer's permissions in BufferCapTable to strictly Read-only!
        if (!buffers.TrySealReadOnly(rwCap, out readOnlyCap, out errorCode))
        {
            _ = buffers.TryFree(rwCap, BootRomOwnerActorId, out _);
            readOnlyCap = default;
            return false;
        }

        return true;
    }

    private static uint? FindTemplateIndexOrNull(LaeradrContainer container, string templateName)
    {
        for (var i = 0; i < container.Templates.Length; i++)
        {
            if (string.Equals(container.Templates[i].Name, templateName, StringComparison.Ordinal))
            {
                return (uint)i;
            }
        }

        return null;
    }
}
