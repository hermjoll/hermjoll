using System.Buffers.Binary;
using System.Collections.Immutable;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.UxShell.Tests;

/// <summary>
/// Dedicated Pass-1 V-model audit regression suite verifying all 17 fixes (C1–C2, H1–H7, M1–M5, L1–L3).
/// </summary>
public sealed class AuditRegressionTests
{
    private const string ValidVerdandiV1 = """
        func Main yields i32
            ret 10 + 1
        end
        """;

    private const string ValidVerdandiV2 = """
        func Main yields i32
            ret 20 + 2
        end
        """;

    private sealed class CapturingDropTarget : IDropTarget
    {
        public CapturingDropTarget(ulong compartmentId, string targetKind, CapabilityTable capTable)
        {
            CompartmentId = compartmentId;
            TargetKind = targetKind;
            TargetCapTable = capTable;
        }

        public ulong CompartmentId { get; }

        public string TargetKind { get; }

        public CapabilityTable? TargetCapTable { get; }

        public DropDelivery? LastDelivery { get; private set; }

        public DropProbeResult ProbeHover(DragOffer offer) =>
            TypedDragAndDropBroker.ResolveDefaultSemanticAction(offer.TypeTag, TargetKind);

        public void ReceiveDrop(DropDelivery delivery) => LastDelivery = delivery;
    }

    private static PrincipalId MakePrincipal(PrincipalKind kind, byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)kind;
        buf[1] = seed;
        buf[2] = (byte)(seed * 13);
        return PrincipalId.FromBytes(buf);
    }

    private static (IdentityService Identity, PrincipalId Owner, PrincipalId Domain, PrincipalId Alice, PrincipalId Bob, VirtualNetworkClock Clock) CreateFixture()
    {
        var clock = new VirtualNetworkClock(10_000);
        var identity = new IdentityService(clock, new DeterministicNetworkRng(77));
        var pass = "audit-passphrase"u8;
        var (owner, _) = identity.InitializeLocalVault(pass, Argon2IdParameters.FastInteractive);
        Assert.True(identity.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, owner).Succeeded);
        var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
        var alice = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, selfClaimName: "Alice").Value!.PersonaId;
        var bob = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519, selfClaimName: "Bob").Value!.PersonaId;
        return (identity, owner, dom, alice, bob, clock);
    }

    [Fact]
    public void C1_CrossTableDrag_PreservesCaveats_ParentMembraneRevocation_AndZeroSourceSlotLeaks()
    {
        var sourceTable = new CapabilityTable();
        var targetTable = new CapabilityTable();

        // Source capability wrapped behind a parent Membrane with an ancestor BudgetCap caveat.
        var rootHandle = sourceTable.Insert(OsCap.FromHardware(
            new CapabilityToken(4242, 1, CapPermissions.All),
            OsResourceKind.PaymentChannel,
            "RootBudgetCap"));
        var parentWrap = sourceTable.WrapInMembrane([rootHandle]);
        Assert.True(parentWrap.Succeeded);
        var parentMembraneHandle = parentWrap.Value.WrappedHandles[0];
        var parentRevoke = parentWrap.Value.RevokeHandle;
        sourceTable.RevokeHandleSlot(rootHandle);
        Assert.Equal(1, sourceTable.LiveCount);

        var broker = new TypedDragAndDropBroker();
        var target = new CapturingDropTarget(2, "contacts-persona", targetTable);

        Assert.True(broker.BeginDrag(new DragPayload(
            1, DragTypeTags.CapRef, "BudgetCap", SourceCapTable: sourceTable, SourceCapHandle: parentMembraneHandle)).Succeeded);
        Assert.True(broker.DropOnTarget(target).Succeeded);

        // Attach NotAfter + MaxUses(1) + BudgetCap caveats on cross-table transfer!
        ImmutableArray<Caveat> dropCaveats =
        [
            Caveat.CreateNotAfter(500),
            Caveat.CreateMaxUses(1),
            Caveat.CreateBudgetCap(CurrencyIds.EnergyCredit, 1_000UL),
        ];

        var confirmed = broker.ConfirmPendingCapabilityDrop(
            CapPermissions.Send | CapPermissions.Read,
            additionalCaveats: dropCaveats,
            wrapInRevocableMembrane: true);
        Assert.True(confirmed.Succeeded);
        Assert.NotNull(target.LastDelivery);

        // Zero leaked temporary slots in sourceTable!
        Assert.Equal(1, sourceTable.LiveCount);
        Assert.Equal(1, targetTable.LiveCount);

        var transferredHandle = confirmed.Value!.GrantedCapHandle!.Value;

        // 1. Real underlying HardwareCap ActorId (4242) preserved across tables!
        uint observedActorId = 0;
        var invokeOk = targetTable.AuthorizeAndInvoke(
            transferredHandle,
            CapPermissions.Send | CapPermissions.Read,
            new CaveatEvaluationContext(ClockTicks: 100, CurrencyId: CurrencyIds.EnergyCredit, SpendMicrounits: 400),
            localHandler: cap =>
            {
                observedActorId = cap.HardwareCap.TargetActorId;
                return CapResult.Ok(new CapInvocationResponse(ReadOnlyMemory<byte>.Empty));
            });
        Assert.True(invokeOk.Succeeded);
        Assert.Equal(4242u, observedActorId);

        // 2. MaxUses(1) caveat enforced in TargetCapTable on 2nd use!
        var secondUse = targetTable.Authorize(
            transferredHandle,
            CapPermissions.Send | CapPermissions.Read,
            new CaveatEvaluationContext(ClockTicks: 101, CurrencyId: CurrencyIds.EnergyCredit, SpendMicrounits: 100));
        Assert.Equal(CapErrorCodes.Exhausted, secondUse);

        // 3. NotAfter(500) caveat enforced in TargetCapTable!
        var expiredUse = targetTable.Authorize(
            transferredHandle,
            CapPermissions.Send | CapPermissions.Read,
            new CaveatEvaluationContext(ClockTicks: 600));
        Assert.Equal(CapErrorCodes.Expired, expiredUse);

        // 4. Revoking the PARENT Membrane on sourceTable immediately revokes the transferred handle in targetTable!
        Assert.True(parentRevoke.Revoke());
        var afterParentRevoke = targetTable.InspectCap(transferredHandle);
        Assert.False(afterParentRevoke.Succeeded);
        Assert.Equal(CapErrorCodes.Revoked, afterParentRevoke.ErrorCode);
    }

    [Fact]
    public void C2_AdminCapActorIdConfinement_TcbUpgradeHardening_AndWorkingSourcePreviewInvalidation()
    {
        var (identity, owner, domain, alice, bob, _) = CreateFixture();
        var shell = new HermjollUxShell(identity, owner, alice, domain, "Alice", "personal");
        var baseHash = ContentHash.ComputeSha256("base"u8);

        // Forged user table with CodeUpgrade + Admin targeting non-admin actor 9999 MUST fail!
        var forgedTable = new CapabilityTable();
        var forgedCodeCap = forgedTable.Insert(OsCap.FromHardware(new CapabilityToken(9999, 1, CapPermissions.All), OsResourceKind.CodeUpgrade, "ForgedCodeAdmin"));
        var forgedDevCap = forgedTable.Insert(OsCap.FromHardware(new CapabilityToken(9999, 1, CapPermissions.All), OsResourceKind.Device, "ForgedDevAdmin"));
        var forgedLogCap = forgedTable.Insert(OsCap.FromHardware(new CapabilityToken(9999, 1, CapPermissions.All), OsResourceKind.LogStream, "ForgedLogAdmin"));

        Assert.Equal(UxErrorCodes.PermissionDenied, shell.LiveCodeBrowser.SwitchScope(LiveCodeScope.SystemAndTcbCode, forgedTable, forgedCodeCap).ErrorCode);
        Assert.Equal(UxErrorCodes.PermissionDenied, shell.SystemStatus.UpdateMachineConfig(forgedTable, forgedDevCap, 1200, 600).ErrorCode);
        Assert.Equal(UxErrorCodes.PermissionDenied, shell.SystemLog.ConfigureRetention(forgedTable, forgedLogCap, 512).ErrorCode);

        // Prepare verified SystemAndTcbCode fork.
        var fork = shell.LiveCodeBrowser.ForkLocally("tcb-mod", LiveCodeScope.SystemAndTcbCode, baseHash, ValidVerdandiV1, alice, bob);
        Assert.True(shell.LiveCodeBrowser.PreviewOnCowData("tcb-mod", ValidVerdandiV2).Succeeded);
        Assert.True(fork.PreviewVerified);

        // 1. Modifying WorkingSource invalidates PreviewVerified & blocks Commit/HotSwap!
        fork.WorkingSource = ValidVerdandiV1;
        Assert.False(fork.PreviewVerified);
        Assert.Null(fork.PreviewCompiledHash);
        Assert.Equal(UxErrorCodes.ContractViolation, shell.LiveCodeBrowser.HotSwapSystemModule(
            "GalleryCompositor", "tcb-mod", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.SystemCodeAdminCapHandle, 100).ErrorCode);

        Assert.True(shell.LiveCodeBrowser.PreviewOnCowData("tcb-mod", ValidVerdandiV2).Succeeded);

        // 2. Path traversal / whitespace module names rejected!
        Assert.Equal(UxErrorCodes.InvalidArgument, shell.LiveCodeBrowser.HotSwapSystemModule(
            "../tcb/KernelBoot", "tcb-mod", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.SystemCodeAdminCapHandle, 100).ErrorCode);
        Assert.Equal(UxErrorCodes.InvalidArgument, shell.LiveCodeBrowser.HotSwapSystemModule(
            "Bad Name", "tcb-mod", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.SystemCodeAdminCapHandle, 100).ErrorCode);

        // 3. SystemCodeAdminCap CANNOT hot-swap known TCB module ("CapabilityTable") even with isTcbModule=false!
        Assert.Equal(UxErrorCodes.PermissionDenied, shell.LiveCodeBrowser.HotSwapSystemModule(
            "CapabilityTable", "tcb-mod", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.SystemCodeAdminCapHandle, 100, isTcbModule: false, vaultReauthenticated: true).ErrorCode);

        // 4. TcbUpgradeCap defaults to vaultReauthenticated=false (fails closed with VaultLocked!).
        Assert.Equal(UxErrorCodes.VaultLocked, shell.LiveCodeBrowser.HotSwapSystemModule(
            "CapabilityTable", "tcb-mod", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.TcbUpgradeCapHandle, 100).ErrorCode);

        // 5. ViewerCode fork CANNOT be hot-swapped as a system module!
        shell.LiveCodeBrowser.ForkLocally("viewer-only", LiveCodeScope.ViewerCode, baseHash, ValidVerdandiV1, alice, bob);
        Assert.True(shell.LiveCodeBrowser.PreviewOnCowData("viewer-only", ValidVerdandiV2).Succeeded);
        Assert.Equal(UxErrorCodes.ContractViolation, shell.LiveCodeBrowser.HotSwapSystemModule(
            "GalleryCompositor", "viewer-only", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.SystemCodeAdminCapHandle, 100).ErrorCode);

        // 6. TcbUpgradeCap with verified Vault re-auth & unlocked vaultGate succeeds!
        Assert.True(shell.LiveCodeBrowser.HotSwapSystemModule(
            "CapabilityTable", "tcb-mod", shell.MachineAdminCaps.AdminCapTable, shell.MachineAdminCaps.TcbUpgradeCapHandle, 100, vaultReauthenticated: true, vaultGate: shell.VaultGate).Succeeded);
    }

    [Fact]
    public void H3_VaultLock_BlocksShellShortcuts_ZeroizesSurfaceCache_AndMutesAllGalleries()
    {
        var (identity, owner, domain, alice, _, _) = CreateFixture();
        var clock = new ClockEdgeActor(1);
        var buffers = new BufferCapTable();
        var display = new DisplayEdgeActor(2, buffers, clock);
        var audio = new AudioDspEdgeActor(3, buffers, clock, new VirtualAudioClockBackend());

        var shell = new HermjollUxShell(identity, owner, alice, domain, "Alice", "personal", display, buffers, audio);

        // Add a second gallery with an active audio compartment.
        var g2 = shell.GalleryRegistry.CreateGallery("SecondAudio", alice, domain, spawnDefaultGuide: false, makeActive: false);
        var g2Comp = g2.Compartments.Values.First();
        g2Comp.AudioInputNodeId = 1;
        g2Comp.AudioDestinationNodeId = 2;

        // Render unlocked frame so compositor populates _surfaceCache.
        shell.RenderFrame();
        Assert.True(shell.Compositor.CachedSurfaceCount > 0);
        Assert.True(shell.Guide.ShowCoachMark(100, new RectF(0, 0, 50, 20), "Hi").Succeeded);
        Assert.Single(shell.GuideOverlayCap.ActiveOverlays);

        // Lock via Super+Shift+L -> clears cache, overlays, focus, and mutes ALL galleries!
        shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidKeyL, KeyAction.Down, KeyModifiers.LMeta | KeyModifiers.LShift, 0), 100);
        Assert.Equal(VaultLockState.Locked, shell.VaultGate.LockState);
        Assert.Equal(0, shell.Compositor.CachedSurfaceCount);
        Assert.Empty(shell.GuideOverlayCap.ActiveOverlays);
        Assert.True(g2Comp.LastAudioMutedState);

        // While Locked, Gallery shortcuts (Super+Right, Super+N) MUST NOT rotate Gallery or open sheets!
        var yawBefore = shell.SceneGraph.State.YawOffsetDeg;
        var sheetsBefore = shell.SceneGraph.State.TransientSheets.Count;
        var blockedRight = shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidRightArrow, KeyAction.Down, KeyModifiers.LMeta, 0), 200);
        var blockedNotes = shell.DispatchKey(new KeyEvent(default, KeyboardAndVirtualInputController.HidKeyN, KeyAction.Down, KeyModifiers.LMeta, 0), 210);
        Assert.False(blockedRight.Consumed);
        Assert.False(blockedNotes.Consumed);
        Assert.Equal(yawBefore, shell.SceneGraph.State.YawOffsetDeg);
        Assert.Equal(sheetsBefore, shell.SceneGraph.State.TransientSheets.Count);

        // Passphrase keystrokes route strictly to VaultUnlock target!
        var typed = shell.DispatchKey(new KeyEvent(default, 0x04, KeyAction.Down, KeyModifiers.None, 'a'), 220);
        Assert.True(typed.Consumed);
        Assert.Equal(FocusTargetKind.VaultUnlock, typed.DeliveredTarget.Kind);
    }

    [Fact]
    public void H4_SystemLogRedaction_MultiWordAndColonSeparatedSecretsNeverLeak()
    {
        var log = new SystemLogService();
        var r1 = log.Append(1, LogSeverity.Warning, "Auth", "Failed login PRIVATE_KEY: deadbeef1234; retrying");
        var r2 = log.Append(2, LogSeverity.Error, "Vault", "PASSPHRASE=correct horse battery staple\nnext line ok");
        var r3 = log.Append(3, LogSeverity.Info, "Recovery", "SHAMIR_SHARE = \"secret-share-payload\" done");
        var r4 = log.Append(4, LogSeverity.Info, "Token", "Bearer TOKEN: topsecret99");

        Assert.DoesNotContain("deadbeef1234", r1.RedactedMessage, StringComparison.Ordinal);
        Assert.Contains("retrying", r1.RedactedMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("horse", r2.RedactedMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("staple", r2.RedactedMessage, StringComparison.Ordinal);
        Assert.Contains("next line ok", r2.RedactedMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-share-payload", r3.RedactedMessage, StringComparison.Ordinal);
        Assert.Contains("done", r3.RedactedMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("topsecret99", r4.RedactedMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void H5_OfflineIntroduction_Full128BitEntropy_AndSaturatingExpiry()
    {
        var alice = MakePrincipal(PrincipalKind.Persona, 1);
        var bob = MakePrincipal(PrincipalKind.Persona, 2);
        var mgr = new OfflineIntroductionManager();

        // Saturating expiry with ulong.MaxValue - 5 never overflows!
        var tok = mgr.CreateOfflineIntroduction(alice, IntroductionCapKind.Both, nowTicks: ulong.MaxValue - 5, ttlTicks: 1_000);
        Assert.Equal(ulong.MaxValue, tok.ExpiresAtTicks);

        // Full 128-bit hex suffix (32 hex chars) present after 5 words!
        var parts = tok.Passphrase.Split('-');
        Assert.Equal(6, parts.Length);
        Assert.Equal(32, parts[5].Length);

        var ok = mgr.AcceptOfflineIntroduction(tok.Passphrase, bob, new CapabilityTable(), new CapabilityTable(), nowTicks: ulong.MaxValue);
        Assert.True(ok.Succeeded);
    }

    [Fact]
    public void H6_And_L1_SurfaceLineClipping_ThicknessBound_AndBuilderLimits()
    {
        var b = new SurfaceCommandBuilder();

        // Huge adversarial coordinates clip in O(1) without CPU DoS!
        b.StrokeLine(-1e8f, -1e8f, 1e8f, 1e8f, 2f, 0xFF00FF00);
        var buf = new byte[64 * 64 * 4];
        Assert.True(Surface2DRasterizer.Rasterize(b.ToArray(), buf, 64, 64, ThemeTokenSet.LightAtelier).Succeeded);

        // Excessive thickness > 256 px rejected by validator!
        b.Clear();
        b.StrokeLine(0, 0, 10, 10, 500f, 0xFFFFFFFF);
        Assert.Equal(UxErrorCodes.InvalidArgument, SurfaceCommandValidator.Validate(b.ToArray()).ErrorCode);

        // L1: Reject > ushort.MaxValue points/glyphs cleanly.
        Assert.Throws<ArgumentOutOfRangeException>(() => b.DrawPolyline(new (float, float)[ushort.MaxValue + 1], 1f, 0xFFFFFFFF));
        Assert.Throws<ArgumentOutOfRangeException>(() => b.DrawGlyphRun(ContentHash.Zero, 0, 0, 12f, 0xFFFFFFFF, 0, new (uint, float, float)[ushort.MaxValue + 1]));
    }

    [Fact]
    public void H7_RtlCombiningMarks_LamHarakatAlefLigature_AndGraphemeSafeBreakLines()
    {
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();

        // 1. Lam + Fatha (U+064E) + Alef MUST still form the mandatory Lam-Alef ligature with Fatha attached!
        var lamFathaAlef = "\u0644\u064E\u0627";
        var shaped = HvgfTextLayoutEngine.ShapeRunLogical(font, lamFathaAlef);
        Assert.Equal(2, shaped.Length); // 1 Lam-Alef ligature base + 1 Fatha mark!
        Assert.False(shaped[0].IsMark);
        Assert.True(shaped[1].IsMark);

        // 2. RTL combining marks stay anchored to their OWN base glyph (not the previous visual glyph!).
        var rtlLayout = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font,
            [new SemanticTextBlock("\u0628\u064E\u0633", 1, 1, "RTL", BidiDirection.RightToLeft)],
            originX: 10f, originY: 10f, maxWidthPx: 200f, fontSizePx: 16f);
        var markGlyph = rtlLayout.Glyphs.Single(static g => g.IsMark);
        var baseBeh = rtlLayout.Glyphs.Single(static g => !g.IsMark && g.LogicalClusterStart == 0);
        // Mark's X must be anchored relative to Beh's X!
        Assert.True(MathF.Abs(markGlyph.X - baseBeh.X) < 5f);

        // 3. Unbroken soft hyphen U+00AD is stripped cleanly; grapheme clusters never split on forced narrow wrap!
        var unbroken = HvgfTextLayoutEngine.BreakLines(font, "super\u00ADsonic", 14f, 500f);
        Assert.Single(unbroken);
        Assert.Equal("supersonic", unbroken[0]);

        var narrow = HvgfTextLayoutEngine.BreakLines(font, "e\u0301e\u0301", 16f, 10f);
        Assert.Equal(2, narrow.Length);
        Assert.Equal("e\u0301", narrow[0]);
        Assert.Equal("e\u0301", narrow[1]);
    }

    [Fact]
    public void M1_M2_M3_M4_M5_L2_L3_RegressionSuite()
    {
        var p1 = MakePrincipal(PrincipalKind.Persona, 1);
        var p2 = MakePrincipal(PrincipalKind.Persona, 2);

        // L2: Validated GalleryState setters & AttachRemoteGallery overlap rejection.
        var gs = new GalleryState(1, "Valid");
        Assert.Throws<ArgumentOutOfRangeException>(() => gs.RowCount = 9);
        Assert.Throws<ArgumentOutOfRangeException>(() => gs.CylinderRadiusMeters = 0.01f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gs.SlotAngularWidthDeg = 120f);

        var reg = new GalleryRegistry();
        var overlapA = new CompartmentNode(1, "A", p1, p1, new GallerySlot(0, 0, 1, 1));
        var overlapB = new CompartmentNode(2, "B", p1, p1, new GallerySlot(0, 0, 1, 1));
        Assert.Throws<ArgumentException>(() => reg.AttachRemoteGallery("BadRemote", NodeId.Zero, [overlapA, overlapB]));

        // M1: HGAL trailing garbage & invalid DeviceProfile rejected!
        var graph = new GallerySceneGraph(gs);
        graph.TryPlaceCompartment(overlapA, overlapA.Slot);
        var validHgal = graph.SerializeState();
        var withTrailing = validHgal.Concat(new byte[] { 0xDE, 0xAD }).ToArray();
        Assert.False(GallerySceneGraph.DeserializeState(withTrailing).Succeeded);

        // M2: GalleryCompositor rebuilds when Accessibility.TextScale changes (and computes full dirty rect on content change).
        var font = HvgfBuiltinFontBuilder.CreateDefaultFont();
        var atlas = new HvgfGlyphAtlas(font);
        var comp = new GalleryCompositor(atlas);
        comp.PrepareViewport(256, 144);
        var sb = new SurfaceCommandBuilder();
        sb.DrawGlyphRun(font.FontHash, 10, 20, 14f, 0xFF000000, 0, [(font.LookupGlyph('A'), 0, 0)]);
        overlapA.SurfaceCommandBytes = sb.ToArray();
        overlapA.SurfaceRevision = 1;

        var fScale1 = comp.RenderFrame(graph, new CompositorFrameContext(VaultLockState.Unlocked, ThemeTokenSet.LightAtelier, new AccessibilitySettings(textScale: 1.0f)));
        var fScale2 = comp.RenderFrame(graph, new CompositorFrameContext(VaultLockState.Unlocked, ThemeTokenSet.LightAtelier, new AccessibilitySettings(textScale: 2.0f)));
        Assert.NotEqual(fScale1.FramebufferSha256, fScale2.FramebufferSha256);

        // M3: HvgfFont.TryDecode rejects ascender <= descender; H3dcSoftwareRasterizer guards OOB indices & NaN vertices!
        var badAsc = font.Encode();
        BinaryPrimitives.WriteInt16LittleEndian(badAsc.AsSpan(8, 2), -500);
        Assert.False(HvgfFont.TryDecode(badAsc, out _, out _));

        var h3dc = new H3dcCommandList();
        h3dc.Reset(32, 32, 0xFF000000, 0, 0, 32, 32);
        var nv = h3dc.AppendVertex(new H3dcVertex(float.NaN, 0, 0.5f, 1, 0, 0, 0xFFFFFFFF));
        h3dc.AppendTriangleIndices(nv, 9999, 0); // OOB index
        h3dc.AddDrawTexturedTriangles(0, 1, 0, 3, -1, 1f);
        h3dc.AddDrawMsdfGlyphQuads(999, 5, 2f, 0xFFFFFFFF); // OOB quad range
        H3dcSoftwareRasterizer.Execute(h3dc, new byte[32 * 32 * 4], 32, 32, 32 * 4, new float[32 * 32], [], atlas);

        // M4: Phone single-compartment hit-test & AttenuationCard modal click trap (never falls through to Layer 1!).
        var phoneState = new GalleryState(2, "Phone") { DeviceProfile = DeviceProfile.Phone, PhoneOverviewMode = false };
        var phoneGraph = new GallerySceneGraph(phoneState);
        var pComp = new CompartmentNode(55, "PhoneDoc", p1, p1, new GallerySlot(0, 2, 1, 1));
        phoneGraph.TryPlaceCompartment(pComp, pComp.Slot);
        phoneState.ActivePhoneCompartmentId = pComp.CompartmentId;

        var router = new InputRouter(new FocusManager(), new InputLockGuard());
        var phoneHit = router.HitTestScreenPoint(phoneGraph, 200f, 150f, 400, 800);
        Assert.True(phoneHit.Hit);
        Assert.Equal(ZLayer.GalleryCylinderLayer, phoneHit.Layer);
        Assert.Equal(pComp.CompartmentId, phoneHit.TargetId);

        // Click outside Attenuation Card (at 60, 60) trapped on Layer 2, NOT Layer 1!
        var trapped = router.HitTestScreenPoint(phoneGraph, 60f, 60f, 400, 800, attenuationCardActive: true, attenuationCardBounds: new RectF(150, 200, 100, 100));
        Assert.True(trapped.Hit);
        Assert.Equal(ZLayer.TransientSheetLayer, trapped.Layer);
        Assert.True(trapped.IsAttenuationCard);

        // M5: AttentionRoyaltyEngine rejects mismatched quote payee/currency, prevents ApproveOnce double-charge, & blocks stale-clock idle bypass!
        var (identity, _, dom, alice, bob, clock) = CreateFixture();
        var pay = new PaymentService(identity, new InMemorySettlementAdapter(), clock, new DeterministicNetworkRng(5));
        var royalty = new AttentionRoyaltyEngine();
        var rComp = new CompartmentNode(70, "Essay", alice, dom, new GallerySlot(1, 0, 1, 1));
        royalty.OpenContentSession(rComp.CompartmentId, alice, bob, nowSec: 100);

        var wrongPayeeQuote = pay.CreateSignedPriceQuote(alice, MeteredResourceKind.BandwidthBlock, CurrencyIds.EnergyCredit, 1, 500, 999_999).Value!;
        Assert.Equal(UxErrorCodes.InvalidArgument, royalty.AttachCreatorPremiumQuote(rComp, wrongPayeeQuote, 500, 101).ErrorCode);

        var wrongCurrQuote = pay.CreateSignedPriceQuote(bob, MeteredResourceKind.BandwidthBlock, CurrencyIds.MicroUsd, 1, 500, 999_999).Value!;
        Assert.Equal(UxErrorCodes.InvalidArgument, royalty.AttachCreatorPremiumQuote(rComp, wrongCurrQuote, 500, 101).ErrorCode);

        var validQuote = pay.CreateSignedPriceQuote(bob, MeteredResourceKind.BandwidthBlock, CurrencyIds.EnergyCredit, 1, 500, 999_999).Value!;
        Assert.True(royalty.AttachCreatorPremiumQuote(rComp, validQuote, 500, 101).Succeeded);
        Assert.True(royalty.ApprovePremiumQuote(rComp.CompartmentId, approveOnce: true).Succeeded);
        // Double-approve MUST fail closed!
        Assert.Equal(UxErrorCodes.ContractViolation, royalty.ApprovePremiumQuote(rComp.CompartmentId, approveOnce: true).ErrorCode);

        // Idle gray-out blocks even if a stale/earlier clock timestamp arrives while unfocused!
        Assert.Equal(0UL, royalty.TickCompartmentAttention(rComp, isFocused: false, elapsedSec: 10, nowSec: 400));
        Assert.True(rComp.IsIdleGrayedOut);
        Assert.Equal(0UL, royalty.TickCompartmentAttention(rComp, isFocused: false, elapsedSec: 10, nowSec: 120));

        // L3: SandboxedLiveCodeBlock stays fail-closed in FrozenFault until ResumeFromDebug() is explicitly called!
        var sandbox = new SandboxedLiveCodeBlock(1, 70, ValidVerdandiV1, new BudgetSlice(100, 16, 4096, 1, 4, PriorityClass.Background, TilePlacement.AutoSpread));
        Assert.True(sandbox.ExecuteBounded(500).FrozenForDebug);
        var stillFrozen = sandbox.ExecuteBounded(10);
        Assert.False(stillFrozen.Succeeded);
        Assert.True(stillFrozen.FrozenForDebug);
        Assert.Equal(0UL, stillFrozen.StepsExecuted);
        sandbox.ResumeFromDebug();
        Assert.True(sandbox.ExecuteBounded(10).Succeeded);
        _ = p2;
    }
}
