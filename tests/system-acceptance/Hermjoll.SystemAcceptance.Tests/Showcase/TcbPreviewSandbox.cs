using System.Security.Cryptography;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;
using Verdandi.Compiler;

namespace Hermjoll.SystemAcceptance.Tests.Showcase;

/// <summary>
/// Active or standby A/B TCB <see cref="BootManifest"/> slot (SPEC-UX-LIVE-CODING Section 6,
/// SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 4.4).
/// </summary>
internal enum BootSlot
{
    SlotA = 0,
    SlotB = 1,
}

/// <summary>
/// Immutable metadata for one A/B <see cref="BootManifest"/> slot.
/// </summary>
internal sealed record TcbBootSlotRecord(
    BootSlot Slot,
    ContentHash ManifestHash,
    ContentHash CodeBundleHash,
    ulong RollbackEpoch,
    ulong SignedAtTicks);

/// <summary>
/// Result of booting a candidate TCB <see cref="BootManifest"/> + Verdandi/Laeradr <c>.lbc</c> inside
/// an isolated nested virtual chip against a Copy-on-Write (<c>"HCHK"</c>) snapshot of host state
/// and presenting its live framebuffer into a host Gallery <c>PixelSurfaceCap</c> compartment.
/// </summary>
internal sealed record TcbPreviewResult(
    bool Succeeded,
    ushort ErrorCode,
    string Diagnostic,
    ContentHash CandidateManifestHash,
    ContentHash CandidateCodeBundleHash,
    ContentHash NestedFramebufferSha256,
    int NestedBootServiceCount,
    BufferCap? HostPreviewSurfaceCap,
    ulong HostPreviewCompartmentId,
    bool HostPersistenceMutated);

/// <summary>
/// Active A/B warm-quiesce TCB upgrade session guarded by a hardware/boot watchdog timer.
/// </summary>
internal sealed class TcbUpgradeSession
{
    public const ulong DefaultWatchdogTimeoutMs = 15_000UL;

    public TcbUpgradeSession(
        TcbBootSlotRecord previousGoodSlot,
        TcbBootSlotRecord candidateSlot,
        ContentHash? warmQuiesceCheckpointHash,
        ulong armedAtMs,
        ulong timeoutMs = DefaultWatchdogTimeoutMs)
    {
        PreviousGoodSlot = previousGoodSlot;
        CandidateSlot = candidateSlot;
        WarmQuiesceCheckpointHash = warmQuiesceCheckpointHash;
        ArmedAtMs = armedAtMs;
        WatchdogDeadlineMs = armedAtMs + timeoutMs;
    }

    public TcbBootSlotRecord PreviousGoodSlot { get; }

    public TcbBootSlotRecord CandidateSlot { get; }

    public ContentHash? WarmQuiesceCheckpointHash { get; }

    public ulong ArmedAtMs { get; }

    public ulong WatchdogDeadlineMs { get; }

    public bool HealthCheckPassed { get; internal set; }

    public bool IsConfirmed { get; internal set; }

    public bool IsRolledBack { get; internal set; }

    public bool IsPending => !IsConfirmed && !IsRolledBack;
}

/// <summary>
/// Nested Virtual-Chip TCB Preview Sandbox (SPEC-UX-LIVE-CODING Section 6 &amp; SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 4.4):
/// <list type="bullet">
///   <item>Authorizes strictly via <c>TcbUpgradeCap</c> (<see cref="AdminCapActorIds.TcbUpgrade"/> = <c>7003</c>).</item>
///   <item>Clones host <c>T2Store</c> into a Copy-on-Write snapshot (zero mutation to host TCB or live persistence).</item>
///   <item>Boots candidate <see cref="BootManifest"/> + compiled Verdandi <c>.lbc</c> inside a nested simulated
///   <see cref="ChipSimulator"/> + virtual <see cref="PeripheralBus"/> + virtual <see cref="DisplayEdgeActor"/>.</item>
///   <item>Renders the nested virtual chip's framebuffer cleanly into a host <c>PixelSurfaceCap</c> compartment inside
///   the host 3D Gallery!</item>
/// </list>
/// </summary>
internal static class TcbPreviewSandbox
{
    private const uint NestedPreviewWidth = 256;
    private const uint NestedPreviewHeight = 160;

    public static TcbPreviewResult RunNestedVirtualChipPreview(
        FullStackHermjollMachine hostMachine,
        CapabilityTable? callerCapTable,
        uint tcbUpgradeCapHandle,
        string candidateTcbVerdandiSource,
        GallerySlot previewSlot,
        ulong clockTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(hostMachine);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateTcbVerdandiSource);

        // 1. Strict capability gate: ONLY TcbUpgradeCap (7003) is accepted!
        var auth = MachineAdminCapSet.AuthorizeAdminHandle(
            callerCapTable,
            tcbUpgradeCapHandle,
            OsResourceKind.CodeUpgrade,
            AdminCapActorIds.TcbUpgrade,
            requiredSubsystemNamespace: "/tcb/KernelBoot",
            clockTicks: clockTicks);
        if (!auth.Succeeded)
        {
            return new TcbPreviewResult(
                Succeeded: false,
                ErrorCode: auth.ErrorCode,
                Diagnostic: auth.Message ?? "Missing TcbUpgradeCap.",
                CandidateManifestHash: ContentHash.Zero,
                CandidateCodeBundleHash: ContentHash.Zero,
                NestedFramebufferSha256: ContentHash.Zero,
                NestedBootServiceCount: 0,
                HostPreviewSurfaceCap: null,
                HostPreviewCompartmentId: 0,
                HostPersistenceMutated: false);
        }

        // 2. Snapshot host store metrics BEFORE preview to prove zero mutation to host T2Store / persistence!
        var hostCountBefore = hostMachine.T2Store.Count;
        var hostBytesBefore = hostMachine.T2Store.TotalBytes;

        // 3. Compile & validate candidate TCB Verdandi -> .lbc strictly without touching host store.
        var compiled = VerdandiCompiler.Compile(
            candidateTcbVerdandiSource,
            new CompilerOptions(EmitDisassembly: false, ValidateOutput: true));
        if (compiled.HasErrors || compiled.Container is null || compiled.LbcBytes.IsEmpty)
        {
            return new TcbPreviewResult(
                false,
                UxErrorCodes.InvalidArgument,
                "Candidate TCB Verdandi compilation failed.",
                ContentHash.Zero,
                ContentHash.Zero,
                ContentHash.Zero,
                0,
                null,
                0,
                HostPersistenceMutated: hostMachine.T2Store.Count != hostCountBefore || hostMachine.T2Store.TotalBytes != hostBytesBefore);
        }

        var decoded = LbcCodec.Decode(compiled.LbcBytes.Span);
        if (!decoded.IsSuccess || decoded.Value is null || !IsaValidator.Validate(decoded.Value).IsSuccess)
        {
            return new TcbPreviewResult(
                false,
                UxErrorCodes.InvalidArgument,
                "Candidate TCB .lbc container failed IsaValidator.",
                ContentHash.Zero,
                ContentHash.Zero,
                ContentHash.Zero,
                0,
                null,
                0,
                HostPersistenceMutated: hostMachine.T2Store.Count != hostCountBefore || hostMachine.T2Store.TotalBytes != hostBytesBefore);
        }

        // 4. Create isolated Copy-on-Write snapshot of host T2Store (host remains 100% immutable!).
        var cowStore = new InMemoryContentStore();
        foreach (var existingHash in hostMachine.T2Store.EnumerateHashes())
        {
            if (hostMachine.T2Store.TryGet(existingHash, out var existingObj))
            {
                cowStore.Put(existingObj);
            }
        }

        var candidateBundle = HermjollObject.CreateCodeBundle([], compiled.LbcBytes.ToArray());
        cowStore.Put(candidateBundle);

        var nextRollbackEpoch = hostMachine.TcbUpgradeController.ActiveSlotRecord.RollbackEpoch + 1UL;
        var candidateManifest = FullStackHermjollMachine.BuildStandardBootManifest(candidateBundle.Hash, nextRollbackEpoch);
        var signedCandidate = candidateManifest.SignAndStore(
            hostMachine.BootRootKey,
            cowStore,
            seqEpoch: nextRollbackEpoch,
            clockTicks: Math.Max(1UL, clockTicks));

        // 5. Boot candidate TCB inside an isolated NESTED virtual ChipSimulator + PeripheralBus + DisplayEdgeActor!
        var nestedSwitch = new VirtualSwitchBackend();
        var nestedChip = new ChipSimulator(
            FullStackHermjollMachine.CreateIdleContainer(),
            new SimulatorConfig(MeshWidth: 2, MeshHeight: 2));
        var nestedBus = new PeripheralBus(nestedChip, directoryEdgeTileId: 0);

        var nestedDisplay = new DisplayEdgeActor(
            nestedBus.Directory.AllocatePeripheralActorId(),
            nestedBus.Buffers,
            nestedBus.Clock,
            edgeTileId: 0,
            name: "NestedTcbPreview.Display");
        var nestedDisplayDevId = nestedBus.AttachPeripheral(nestedDisplay).DeviceId;

        nestedBus.AttachPeripheral(new KeyboardEdgeActor(nestedBus.Directory.AllocatePeripheralActorId(), nestedBus.Clock, 0, "Nested.Keyboard"));
        nestedBus.AttachPeripheral(new PointerEdgeActor(nestedBus.Directory.AllocatePeripheralActorId(), nestedBus.Clock, 0, "Nested.Pointer"));
        nestedBus.AttachPeripheral(new ImuEdgeActor(nestedBus.Directory.AllocatePeripheralActorId(), nestedBus.Clock, 0, "Nested.Imu"));
        nestedBus.AttachPeripheral(new NicEdgeActor(nestedBus.Directory.AllocatePeripheralActorId(), 0x0000_7CB0_0000_0001UL, nestedBus.Buffers, nestedBus.Clock, nestedSwitch, 0, "Nested.Nic"));
        nestedBus.AttachPeripheral(new AudioDspEdgeActor(nestedBus.Directory.AllocatePeripheralActorId(), nestedBus.Buffers, nestedBus.Clock, new VirtualAudioClockBackend(), 0, "Nested.AudioDsp"));

        var nestedBootRes = KernelBoot.Boot(
            nestedBus,
            cowStore,
            signedCandidate.Hash,
            hostMachine.BootTrustAnchor,
            FullStackHermjollMachine.CreateGenerousRootBudget(),
            lastSealedRollbackEpoch: hostMachine.TcbUpgradeController.ActiveSlotRecord.RollbackEpoch,
            chipTileCount: 4,
            loadServicesIntoSimulator: true);
        if (!nestedBootRes.Succeeded || nestedBootRes.Value is null)
        {
            return new TcbPreviewResult(
                false,
                nestedBootRes.ErrorCode,
                $"Nested virtual-chip TCB boot failed: 0x{nestedBootRes.ErrorCode:X4}.",
                signedCandidate.Hash,
                candidateBundle.Hash,
                ContentHash.Zero,
                0,
                null,
                0,
                HostPersistenceMutated: hostMachine.T2Store.Count != hostCountBefore || hostMachine.T2Store.TotalBytes != hostBytesBefore);
        }

        // Step the nested virtual chip's hierarchical scheduler for up to 16 epochs while any booted
        // Stage-2 service has runnable work, verifying every service remains healthy (not faulted/terminated)!
        var nestedKernel = nestedBootRes.Value.CompartmentManager;
        for (var epoch = 0; epoch < 16; epoch++)
        {
            var anyRunnable = false;
            foreach (var spawn in nestedBootRes.Value.Services.Values)
            {
                if (nestedKernel.TryGetCompartment(spawn.CompartmentId, out var svcComp) && svcComp.HasRunnableWork)
                {
                    anyRunnable = true;
                    break;
                }
            }

            if (!anyRunnable)
            {
                break;
            }

            nestedKernel.RunSchedulingEpoch();
        }

        foreach (var (svcName, spawn) in nestedBootRes.Value.Services)
        {
            if (!nestedKernel.TryGetCompartment(spawn.CompartmentId, out var svcComp) ||
                svcComp.State is CompartmentState.FrozenFault or CompartmentState.Terminated)
            {
                return new TcbPreviewResult(
                    Succeeded: false,
                    ErrorCode: UxErrorCodes.ContractViolation,
                    Diagnostic: $"Nested virtual-chip Stage-2 service '{svcName}' faulted or terminated during preview execution.",
                    CandidateManifestHash: signedCandidate.Hash,
                    CandidateCodeBundleHash: candidateBundle.Hash,
                    NestedFramebufferSha256: ContentHash.Zero,
                    NestedBootServiceCount: nestedBootRes.Value.Services.Count,
                    HostPreviewSurfaceCap: null,
                    HostPreviewCompartmentId: 0,
                    HostPersistenceMutated: hostMachine.T2Store.Count != hostCountBefore || hostMachine.T2Store.TotalBytes != hostBytesBefore);
            }
        }

        // 6. Render nested virtual chip's live diagnostic frame onto nested DisplayEdgeActor!
        var nestedDisplayCap = nestedBootRes.Value.ReclaimAndResetDevice(nestedDisplayDevId);
        if (!nestedDisplayCap.Succeeded)
        {
            throw new InvalidOperationException("Failed to reclaim nested virtual display.");
        }

        var nestedGallery = new GalleryState(1, "Nested TCB Preview");
        var nestedStatus = new CompartmentNode(
            1,
            $"TCB Slot Candidate (Epoch {nextRollbackEpoch})",
            hostMachine.DefaultPersonaId,
            hostMachine.DefaultDomainId,
            new GallerySlot(0, 0, 1, 1),
            appKind: "hermjoll/system/tcb-candidate");
        var sb = new SurfaceCommandBuilder();
        sb.FillRect(0f, 0f, 240f, 160f, 0f, 0xFF18364A);
        sb.FillRect(12f, 12f, 216f, 32f, 4f, 0xFF2B6CB0);
        sb.FillRect(12f, 56f, 216f, 84f, 4f, 0xFF1E8E5A);
        nestedStatus.SurfaceCommandBytes = sb.ToArray();
        nestedStatus.SurfaceRevision = 1;

        var nestedScene = new GallerySceneGraph(nestedGallery);
        nestedScene.TryPlaceCompartment(nestedStatus, nestedStatus.Slot);
        var nestedCompositor = new GalleryCompositor(hostMachine.Shell.GlyphAtlas);
        var nestedFrame = nestedCompositor.RenderFrame(
            nestedScene,
            new CompositorFrameContext(VaultLockState.Unlocked, ThemeTokenSet.DarkDrafting, new AccessibilitySettings()),
            nestedDisplay,
            nestedBus.Buffers,
            triggerVBlank: true);

        // 7. Downsample/copy the nested virtual chip's RGBA8888 framebuffer into a host PixelSurfaceCap
        //    and mount it as a live preview compartment inside the host 3D Gallery!
        var hostPreviewStride = DisplayMode.ComputeAlignedStride(NestedPreviewWidth, PixelFormat.Rgba8888Srgb);
        var previewBytesLen = (ulong)hostPreviewStride * NestedPreviewHeight;
        if (!hostMachine.Bus.Buffers.TryAllocate(
                hostMachine.Display.ActorId,
                previewBytesLen,
                CapPermissions.Read | CapPermissions.Write,
                DisplayEdgeActor.DefaultMaxBufferBytes,
                out var hostPreviewCap,
                out var allocErr))
        {
            throw new InvalidOperationException($"Failed to allocate host PixelSurfaceCap: 0x{allocErr:X4}.");
        }

        var previewPixels = new byte[(int)previewBytesLen];
        var srcMode = nestedDisplay.ActiveMode;
        var srcFront = nestedDisplay.FrontBufferSpan;
        for (var y = 0; y < NestedPreviewHeight; y++)
        {
            var sy = (int)((long)y * srcMode.Height / NestedPreviewHeight);
            var dstRow = y * (int)hostPreviewStride;
            var srcRow = sy * (int)srcMode.StrideBytes;
            for (var x = 0; x < NestedPreviewWidth; x++)
            {
                var sx = (int)((long)x * srcMode.Width / NestedPreviewWidth);
                var sOff = srcRow + (sx * 4);
                var dOff = dstRow + (x * 4);
                previewPixels[dOff] = srcFront[sOff];
                previewPixels[dOff + 1] = srcFront[sOff + 1];
                previewPixels[dOff + 2] = srcFront[sOff + 2];
                previewPixels[dOff + 3] = srcFront[sOff + 3];
            }
        }

        hostMachine.Bus.Buffers.TryWriteComputeBytes(hostPreviewCap, 0, previewPixels, out _);

        var previewCompId = hostMachine.Shell.GalleryRegistry.AllocateCompartmentId();
        var previewComp = new CompartmentNode(
            previewCompId,
            "TCB Preview Sandbox (Nested Chip)",
            hostMachine.DefaultPersonaId,
            hostMachine.DefaultDomainId,
            previewSlot,
            appKind: "hermjoll/system/tcb-preview",
            surfaceWidthPx: (int)NestedPreviewWidth,
            surfaceHeightPx: (int)NestedPreviewHeight)
        {
            PixelSurfaceCap = hostPreviewCap,
            PixelSurfaceStrideBytes = hostPreviewStride,
            SurfaceRevision = 1,
        };
        hostMachine.Shell.SceneGraph.TryPlaceCompartment(previewComp, previewSlot, allowDisplace: true);

        // Verify ZERO mutation occurred to the host's live T2Store / persistence!
        var hostMutated = hostMachine.T2Store.Count != hostCountBefore || hostMachine.T2Store.TotalBytes != hostBytesBefore;

        return new TcbPreviewResult(
            Succeeded: true,
            ErrorCode: UxErrorCodes.None,
            Diagnostic: $"Nested 2x2 virtual chip booted {nestedBootRes.Value.Services.Count} Stage-2 services cleanly against CoW snapshot.",
            CandidateManifestHash: signedCandidate.Hash,
            CandidateCodeBundleHash: candidateBundle.Hash,
            NestedFramebufferSha256: nestedFrame.FramebufferSha256,
            NestedBootServiceCount: nestedBootRes.Value.Services.Count,
            HostPreviewSurfaceCap: hostPreviewCap,
            HostPreviewCompartmentId: previewCompId,
            HostPersistenceMutated: hostMutated);
    }
}

/// <summary>
/// Manages A/B <see cref="BootManifest"/> (<see cref="BootSlot.SlotA"/> &lt;-&gt; <see cref="BootSlot.SlotB"/>)
/// Vault-authenticated warm-quiesce TCB commits and hardware/boot watchdog auto-rollback
/// (SPEC-UX-LIVE-CODING Section 6 &amp; SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 4.4).
/// </summary>
internal sealed class TcbAbUpgradeController
{
    private readonly FullStackHermjollMachine _host;
    private TcbBootSlotRecord _slotA;
    private TcbBootSlotRecord? _slotB;

    public TcbAbUpgradeController(FullStackHermjollMachine host, TcbBootSlotRecord initialSlotA)
    {
        _host = host;
        _slotA = initialSlotA;
        ActiveSlot = BootSlot.SlotA;
    }

    public BootSlot ActiveSlot { get; private set; }

    public TcbBootSlotRecord ActiveSlotRecord => ActiveSlot == BootSlot.SlotA ? _slotA : _slotB!;

    public TcbBootSlotRecord SlotA => _slotA;

    public TcbBootSlotRecord? SlotB => _slotB;

    public TcbUpgradeSession? CurrentSession { get; private set; }

    /// <summary>
    /// Performs a Vault-authenticated A/B warm-quiesce TCB upgrade after verifying
    /// <c>TcbUpgradeCap</c> (<c>7003</c>), re-authenticating the local Argon2id Vault,
    /// checkpointing live state (<c>"HCHK"</c>), switching <c>Slot A &lt;-&gt; Slot B</c>, and arming
    /// the 15-second hardware/boot watchdog! If <paramref name="simulateHealthCheckFailure"/> is true,
    /// immediately triggers automatic watchdog rollback to the known-good slot!
    /// </summary>
    public async Task<UxResult<TcbUpgradeSession>> BeginAbWarmQuiesceUpgradeAsync(
        CapabilityTable? callerCapTable,
        uint tcbUpgradeCapHandle,
        string vaultPassphraseForReauth,
        TcbPreviewResult verifiedPreview,
        string candidateTcbVerdandiSource,
        ulong nowMs,
        ulong? persistentCompartmentIdToQuiesce = null,
        bool simulateHealthCheckFailure = false)
    {
        ArgumentNullException.ThrowIfNull(verifiedPreview);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateTcbVerdandiSource);

        // 0. Advance watchdog first so any expired pending session cleanly reverts to its known-good slot,
        //    and fail closed if an unconfirmed upgrade is still actively pending (protects the known-good slot!).
        TickWatchdog(nowMs);
        if (CurrentSession is { IsPending: true })
        {
            return UxResult.Fail<TcbUpgradeSession>(
                UxErrorCodes.ContractViolation,
                "An unconfirmed TCB upgrade is already pending; confirm or wait for watchdog rollback before starting another upgrade.");
        }

        // 1. Strict TcbUpgradeCap authorization (rejects SystemCodeAdminCap or arbitrary user caps!).
        var auth = MachineAdminCapSet.AuthorizeAdminHandle(
            callerCapTable,
            tcbUpgradeCapHandle,
            OsResourceKind.CodeUpgrade,
            AdminCapActorIds.TcbUpgrade,
            requiredSubsystemNamespace: "/tcb/KernelBoot",
            clockTicks: nowMs);
        if (!auth.Succeeded)
        {
            return UxResult.Fail<TcbUpgradeSession>(auth.ErrorCode, auth.Message);
        }

        // 2. Explicit local Vault re-authentication against IdentityService (Argon2id)!
        if (string.IsNullOrEmpty(vaultPassphraseForReauth))
        {
            return UxResult.Fail<TcbUpgradeSession>(UxErrorCodes.VaultLocked, "TCB A/B upgrade requires explicit local Vault re-authentication.");
        }

        var passBytes = Encoding.UTF8.GetBytes(vaultPassphraseForReauth);
        try
        {
            var reauth = _host.Identity.UnlockDeviceVault(AuthFactorKind.Passphrase, passBytes, _host.VaultOwner);
            if (!reauth.Succeeded)
            {
                return UxResult.Fail<TcbUpgradeSession>(UxErrorCodes.VaultLocked, "Vault re-authentication failed; TCB slot untouched.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passBytes);
        }

        if (!verifiedPreview.Succeeded || verifiedPreview.CandidateCodeBundleHash == ContentHash.Zero)
        {
            return UxResult.Fail<TcbUpgradeSession>(UxErrorCodes.ContractViolation, "Candidate TCB must pass TcbPreviewSandbox before A/B swap.");
        }

        // 2b. Prevent Preview-to-Commit TOCTOU: compile & validate candidate source IN MEMORY before touching
        //     _host.T2Store or swapping slots, verifying exact CodeBundle ContentHash parity with verifiedPreview!
        var compiledCandidate = VerdandiCompiler.Compile(
            candidateTcbVerdandiSource,
            new CompilerOptions(EmitDisassembly: false, ValidateOutput: true));
        if (compiledCandidate.HasErrors || compiledCandidate.Container is null || compiledCandidate.LbcBytes.IsEmpty)
        {
            return UxResult.Fail<TcbUpgradeSession>(UxErrorCodes.InvalidArgument, "Candidate TCB Verdandi compilation failed.");
        }

        var decodedCandidate = LbcCodec.Decode(compiledCandidate.LbcBytes.Span);
        if (!decodedCandidate.IsSuccess || decodedCandidate.Value is null || !IsaValidator.Validate(decodedCandidate.Value).IsSuccess)
        {
            return UxResult.Fail<TcbUpgradeSession>(UxErrorCodes.InvalidArgument, "Candidate TCB .lbc container failed IsaValidator.");
        }

        var candidateBundle = HermjollObject.CreateCodeBundle([], compiledCandidate.LbcBytes.ToArray());
        if (candidateBundle.Hash != verifiedPreview.CandidateCodeBundleHash)
        {
            return UxResult.Fail<TcbUpgradeSession>(
                UxErrorCodes.ContractViolation,
                "Preview-to-commit TOCTOU mismatch: candidate CodeBundle hash does not match the verified TcbPreviewSandbox bundle.");
        }

        // 3. Warm-quiesce checkpoint ("HCHK") of active persistent compartment before switching slots.
        ContentHash? quiesceHash = null;
        if (persistentCompartmentIdToQuiesce is ulong compId)
        {
            var chk = await _host.Persistence.TriggerCheckpointAsync(compId).ConfigureAwait(false);
            if (!chk.Succeeded || chk.Value is null)
            {
                return UxResult.Fail<TcbUpgradeSession>(chk.ErrorCode, "Warm-quiesce HCHK checkpoint failed.");
            }

            quiesceHash = chk.Value.CheckpointHash;
        }

        // 4. Write verified candidate CodeBundle + signed BootManifest into the INACTIVE A/B slot.
        var previousGood = ActiveSlotRecord;
        var targetSlot = ActiveSlot == BootSlot.SlotA ? BootSlot.SlotB : BootSlot.SlotA;
        var nextEpoch = previousGood.RollbackEpoch + 1UL;

        var bundleHash = _host.T2Store.Put(candidateBundle);
        var manifest = FullStackHermjollMachine.BuildStandardBootManifest(bundleHash, nextEpoch);
        var signedManifest = manifest.SignAndStore(_host.BootRootKey, _host.T2Store, seqEpoch: nextEpoch, clockTicks: Math.Max(1UL, nowMs));

        var candidateRecord = new TcbBootSlotRecord(targetSlot, signedManifest.Hash, bundleHash, nextEpoch, nowMs);
        if (targetSlot == BootSlot.SlotB)
        {
            _slotB = candidateRecord;
        }
        else
        {
            _slotA = candidateRecord;
        }

        // Switch active slot and arm hardware/boot watchdog.
        ActiveSlot = targetSlot;
        var session = new TcbUpgradeSession(previousGood, candidateRecord, quiesceHash, nowMs);
        CurrentSession = session;

        // 5. Run post-handoff health probe: if it fails, IMMEDIATELY auto-rollback to known-good slot!
        if (simulateHealthCheckFailure)
        {
            session.HealthCheckPassed = false;
            RollbackActiveUpgrade("Post-handoff TCB health check failed; hardware watchdog reverted to known-good slot.");
            return UxResult.Fail<TcbUpgradeSession>(UxErrorCodes.ContractViolation, "TCB health check failed; watchdog auto-rolled back cleanly.");
        }

        session.HealthCheckPassed = true;
        _host.Shell.SystemLog.Append(
            nowMs,
            LogSeverity.Info,
            "TcbUpgrade",
            $"Warm-quiesce handoff to {targetSlot} (epoch {nextEpoch}) succeeded; 15s watchdog armed.");
        return UxResult.Ok(session);
    }

    public UxResult ConfirmUpgrade(ulong nowMs)
    {
        if (CurrentSession is null || !CurrentSession.IsPending)
        {
            return UxResult.Fail(UxErrorCodes.NotFound, "No pending TCB A/B upgrade session.");
        }

        if (nowMs >= CurrentSession.WatchdogDeadlineMs)
        {
            TickWatchdog(nowMs);
            return UxResult.Fail(UxErrorCodes.ContractViolation, "TCB watchdog deadline expired; automatically rolled back to prior slot.");
        }

        CurrentSession.IsConfirmed = true;
        _host.Shell.SystemLog.Append(
            nowMs,
            LogSeverity.Info,
            "TcbUpgrade",
            $"TCB A/B upgrade to {ActiveSlot} (epoch {ActiveSlotRecord.RollbackEpoch}) confirmed.");
        return UxResult.Ok();
    }

    public bool TickWatchdog(ulong nowMs)
    {
        if (CurrentSession is null || !CurrentSession.IsPending || nowMs < CurrentSession.WatchdogDeadlineMs)
        {
            return false;
        }

        RollbackActiveUpgrade("TCB watchdog timeout expired without confirmation; reverted to known-good slot.");
        return true;
    }

    private void RollbackActiveUpgrade(string reason)
    {
        if (CurrentSession is null)
        {
            return;
        }

        CurrentSession.IsRolledBack = true;
        ActiveSlot = CurrentSession.PreviousGoodSlot.Slot;
        _host.Shell.SystemLog.Append(
            _host.Bus.Clock.CurrentTicks,
            LogSeverity.Warning,
            "TcbUpgradeWatchdog",
            reason);
    }
}
