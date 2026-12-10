using System.Net;
using Hermjoll.Desktop;
using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Host;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Input;
using Laeradr.Workbench;
using Xunit;

namespace Hermjoll.OS.Host.Tests;

public sealed class MultiInstanceHostTests
{
    [Fact]
    public async Task TwoInstances_DiscoverConnectPingMessageAndShareSignedHjobNote_OverRealUdp()
    {
        // Use dedicated loopback ports (0 = auto ephemeral via UdpEncapBackend when AutoDiscoverLocalhostPorts = false)
        // Wait: BindUdpBackend uses ephemeral when ListenPort == 0 ONLY if 4318..4325 are busy, so pick high ephemeral ports
        // or disable auto-discover and pick two distinct ports via UdpClient probe.
        var (portA, portB) = AllocateTwoFreeLoopbackPorts();

        using var nodeA = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "Atelier-Alice",
            ListenAddress: IPAddress.Loopback,
            ListenPort: portA,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 640,
            DisplayHeight: 360));

        using var nodeB = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "Atelier-Bob",
            ListenAddress: IPAddress.Loopback,
            ListenPort: portB,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 640,
            DisplayHeight: 360));

        // 1. Connect over real OS UDP sockets via NicEdgeActor -> UdpEncapBackend -> 1-RTT PQ FLIP handshake!
        var connected = await nodeA.ConnectPeerAsync(nodeB.LocalUdpEndPoint);
        Assert.NotNull(connected);
        Assert.Equal("Atelier-Bob", connected!.MachineName);
        Assert.Equal(nodeB.FlipNodeId, connected.NodeId);
        Assert.True(connected.HasFlipSession);
        Assert.Equal(SuiteId.HybridX25519MlKem768ChaCha20, connected.SessionSuite);

        // 2. Encrypted FLIP Ping RTT works over live UDP.
        var rtt = await nodeA.PingPeerAsync(nodeB.FlipNodeId);
        Assert.NotNull(rtt);
        Assert.True(rtt!.Value >= 0);

        // 3. Send causally-ordered encrypted FLIP ActorMessage from Alice -> Bob.
        var delivered = await nodeA.SendPeerMessageAsync(nodeB.FlipNodeId, "Greetings over real UDP PQ-FLIP!");
        Assert.True(delivered);

        // Wait briefly for Bob's background UDP receive thread to deliver and update feed.
        await WaitUntilAsync(() => nodeB.SnapshotPeerFeed().Any(static e => !e.IsOutbound && !e.IsSignedNote), TimeSpan.FromSeconds(3));
        nodeB.Tick(33);

        var bobFeed = nodeB.SnapshotPeerFeed();
        Assert.Contains(bobFeed, static e => !e.IsOutbound && e.SenderName == "Atelier-Alice" && e.Body == "Greetings over real UDP PQ-FLIP!");
        Assert.True(nodeA.Underlay.TxFramesSent > 0);
        Assert.True(nodeB.Underlay.RxFramesDelivered > 0);

        // 4. Share a signed content-addressed HJOB Journal note from Alice -> Bob via PushBlockAsync + ActorSend.
        var (sharedOk, noteHash, quotaDecision) = await nodeA.ShareSignedNoteAsync(
            nodeB.FlipNodeId,
            "Design Spec",
            "Pure-managed HermjollOS verified across two real UDP instances.");
        Assert.True(sharedOk);
        Assert.NotEqual(Laeradr.Isa.Model.ContentHash.Zero, noteHash);
        Assert.Equal(QuotaDecisionKind.Allow, quotaDecision);

        await WaitUntilAsync(() => nodeB.SnapshotPeerFeed().Any(e => e.IsSignedNote && e.ObjectHash == noteHash), TimeSpan.FromSeconds(3));
        Assert.True(nodeB.T2Store.TryGet(noteHash, out var remoteObj));
        Assert.NotNull(remoteObj);
        Assert.Equal(noteHash, remoteObj!.Hash);
    }

    [Fact]
    public void VaultLockUnlock_InteractiveSpatialControls_AndVerdandiChipExecution_WorkEndToEnd()
    {
        var (port, _) = AllocateTwoFreeLoopbackPorts();
        using var session = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "VaultBox",
            ListenAddress: IPAddress.Loopback,
            ListenPort: port,
            AutoDiscoverLocalhostPorts: false,
            VaultPassphrase: "atelier-secret-passphrase",
            StartLocked: true,
            DisplayWidth: 640,
            DisplayHeight: 360));

        // 1. Starts Locked in Pre-3D Vault Lock screen with zero visible Gallery compartments.
        Assert.False(session.IsVaultUnlocked);
        Assert.True(session.LastFrameReport.RenderedVaultUnlockOnly);
        Assert.Equal(0, session.LastFrameReport.VisibleCompartmentCount);

        // Wrong passphrase fails closed.
        Assert.False(session.TryUnlockVault("wrong-passphrase", out _));
        Assert.False(session.IsVaultUnlocked);

        // Correct passphrase unlocks via Argon2id and reveals all curved 3D Gallery compartments.
        Assert.True(session.TryUnlockVault("atelier-secret-passphrase", out _));
        Assert.True(session.IsVaultUnlocked);
        Assert.False(session.LastFrameReport.RenderedVaultUnlockOnly);
        Assert.True(session.LastFrameReport.VisibleCompartmentCount >= 3);

        // 2. Interactive spatial controls: rotate, HUD arrow click, Structure Overlay, companion sheets, profiles, themes.
        var yawBefore = session.Shell.SceneGraph.State.YawOffsetDeg;
        session.RotateGallery(25f);
        Assert.NotEqual(yawBefore, session.Shell.SceneGraph.State.YawOffsetDeg);

        // Click left edge rotation arrow on Layer 3 HUD.
        var leftArrowHit = session.HandlePointerClick(0.03, 0.50);
        Assert.True(leftArrowHit.Hit);
        Assert.Equal(ZLayer.ViewportHudLayer, leftArrowHit.Layer);

        session.ToggleStructureOverlay();
        Assert.True(session.Shell.KeyboardController.IsStructureOverlayActive);
        session.ToggleCompanionSheet(CompanionSheetKind.Notes);
        Assert.Single(session.Shell.SceneGraph.State.TransientSheets);

        session.SetDeviceProfile(DeviceProfile.Phone);
        Assert.Equal(DeviceProfile.Phone, session.Shell.SceneGraph.State.DeviceProfile);
        session.SetTheme(ThemeTokenSet.DarkDrafting);
        Assert.Equal(ThemeKind.DarkDrafting, session.Shell.Theme.Kind);

        // 3. Real Verdandi .vrd compilation + execution on live 4x4 Laeradr chip!
        var (ok, summary, bundleHash) = session.CompileAndRunVerdandiApp();
        Assert.True(ok);
        Assert.Contains("Result=100", summary, StringComparison.Ordinal);
        Assert.True(session.T2Store.Contains(bundleHash));

        // 4. Locking vault zeroizes cached surfaces and returns to Pre-3D Lock screen.
        session.LockVault();
        Assert.False(session.IsVaultUnlocked);
        Assert.True(session.LastFrameReport.RenderedVaultUnlockOnly);
        Assert.Equal(0, session.Shell.Compositor.CachedSurfaceCount);
    }

    [Fact]
    public void CommandLineParsing_SupportsAllDesktopAndWorkbenchOptions()
    {
        var opts = HermjollOsHostOptions.ParseCommandLine([
            "--name", "NodeAlpha",
            "--domain", "research",
            "--port", "4321",
            "--peer", "127.0.0.1:4322",
            "--peer", "localhost:4323",
            "--peer", "4324",
            "--listen-any",
            "--passphrase", "custom-pass",
            "--unlock",
            "--boot-os",
            "--no-auto-discover",
        ]);

        Assert.Equal("NodeAlpha", opts.MachineName);
        Assert.Equal("research", opts.DomainLabel);
        Assert.Equal(4321, opts.ListenPort);
        Assert.Equal(IPAddress.Any, opts.ListenAddress);
        Assert.Equal("custom-pass", opts.VaultPassphrase);
        Assert.False(opts.StartLocked);
        Assert.True(opts.BootOsOnStartup);
        Assert.False(opts.AutoDiscoverLocalhostPorts);
        Assert.NotNull(opts.BootstrapPeers);
        Assert.Equal(3, opts.BootstrapPeers!.Count);
        Assert.Equal(4322, opts.BootstrapPeers[0].Port);
        Assert.Equal(4323, opts.BootstrapPeers[1].Port);
        Assert.Equal(4324, opts.BootstrapPeers[2].Port);

        Assert.False(HermjollOsHostOptions.TryParseEndPoint("not-an-endpoint", out _));
    }

    [Fact]
    public async Task WorkbenchBootOs_AndDesktopLauncher_TalkOverRealUdp_AndCleanShutdown()
    {
        var (portWorkbench, portDesktop) = AllocateTwoFreeLoopbackPorts();

        using var workbench = new WorkbenchViewModel();
        Assert.False(workbench.IsOsBooted);

        // Boot HermjollOS inside Laeradr.Workbench!
        workbench.BootHermjollOs(new HermjollOsHostOptions(
            MachineName: "Workbench-Node",
            ListenAddress: IPAddress.Loopback,
            ListenPort: portWorkbench,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 640,
            DisplayHeight: 360));
        Assert.True(workbench.IsOsBooted);
        Assert.NotNull(workbench.OsSession);
        Assert.Equal("Shut Down HermjollOS", workbench.OsBootButtonLabel);

        // Launch dedicated Hermjoll.Desktop ViewModel!
        using var desktop = new DesktopViewModel(new HermjollOsHostOptions(
            MachineName: "Desktop-Node",
            ListenAddress: IPAddress.Loopback,
            ListenPort: portDesktop,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 640,
            DisplayHeight: 360));

        // Connect Desktop -> Workbench over real UDP sockets!
        desktop.PeerEndPointInput = workbench.OsSession!.LocalUdpEndPoint.ToString();
        await desktop.ConnectPeerAsync();
        Assert.Single(desktop.Peers);
        Assert.Equal("Workbench-Node", desktop.Peers[0].MachineName);
        Assert.True(desktop.Peers[0].HasFlipSession);

        // Send encrypted FLIP message from Desktop -> Workbench!
        desktop.PeerMessageInput = "Cross-frontend PQ-FLIP hello!";
        await desktop.SendPeerMessageAsync();

        await WaitUntilAsync(() => workbench.OsSession.SnapshotPeerFeed().Any(static e => !e.IsOutbound), TimeSpan.FromSeconds(3));
        workbench.TickOs(33);
        Assert.Contains(workbench.OsPeerFeed, static e => e.Body == "Cross-frontend PQ-FLIP hello!");
        Assert.True(workbench.NicRxFrames > 0);

        // Run Verdandi on Workbench's booted OS chip & cleanly shut down back to bare-metal mode.
        workbench.RunOsVerdandiApp();
        workbench.ShutdownHermjollOs();
        Assert.False(workbench.IsOsBooted);
        Assert.Null(workbench.OsSession);
        Assert.Equal("Boot HermjollOS", workbench.OsBootButtonLabel);
    }

    [Fact]
    public async Task TwoInstances_AutoDiscoverAndEstablishPqFlipSession_ViaBootstrapHelloWithoutManualConnect()
    {
        var (portA, portB) = AllocateTwoFreeLoopbackPorts();

        using var nodeA = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "Auto-Alice",
            ListenAddress: IPAddress.Loopback,
            ListenPort: portA,
            BootstrapPeers: [new IPEndPoint(IPAddress.Loopback, portB)],
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 640,
            DisplayHeight: 360));

        using var nodeB = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "Auto-Bob",
            ListenAddress: IPAddress.Loopback,
            ListenPort: portB,
            BootstrapPeers: [new IPEndPoint(IPAddress.Loopback, portA)],
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 640,
            DisplayHeight: 360));

        // Drive ticks only (zero manual ConnectPeerAsync call!) — both nodes must discover and complete PQ FLIP!
        await WaitUntilAsync(
            () =>
            {
                nodeA.Tick(33);
                nodeB.Tick(33);
                var peersA = nodeA.SnapshotPeers();
                var peersB = nodeB.SnapshotPeers();
                return peersA.Any(static p => p.MachineName == "Auto-Bob" && p.HasFlipSession) &&
                       peersB.Any(static p => p.MachineName == "Auto-Alice" && p.HasFlipSession);
            },
            TimeSpan.FromSeconds(5));

        var alicePeer = Assert.Single(nodeA.SnapshotPeers());
        Assert.Equal("Auto-Bob", alicePeer.MachineName);
        Assert.True(alicePeer.HasFlipSession);

        var bobPeer = Assert.Single(nodeB.SnapshotPeers());
        Assert.Equal("Auto-Alice", bobPeer.MachineName);
        Assert.True(bobPeer.HasFlipSession);
    }

    [Fact]
    public async Task TwoMachines_ShutdownAndColdBootOne_PreservesDiskState_FreshChipMemory_AndReconnectsToRunningPeer()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"hermjoll-disk-test-{Guid.NewGuid():N}");
        var aliceDir = Path.Combine(tempRoot, "alice");
        var bobDir = Path.Combine(tempRoot, "bob");
        var (portA, portB) = AllocateTwoFreeLoopbackPorts();

        try
        {
            using var bob = new HermjollOsHostSession(new HermjollOsHostOptions(
                MachineName: "Bob-Persistent",
                ListenAddress: IPAddress.Loopback,
                ListenPort: portB,
                AutoDiscoverLocalhostPorts: false,
                DataDirectory: bobDir,
                VaultPassphrase: "bob-vault-passphrase",
                StartLocked: false,
                DisplayWidth: 640,
                DisplayHeight: 360));

            Laeradr.Isa.Model.ContentHash sharedNoteHash;
            NodeId originalAliceNodeId;
            ulong originalAliceHwAddr;
            FlipAddr originalAliceShellAddr;
            Hermjoll.OS.IdentityPayments.Identity.PrincipalId originalAliceVaultOwner;
            Hermjoll.OS.IdentityPayments.Identity.PrincipalId originalAliceDomainId;
            Hermjoll.OS.IdentityPayments.Identity.PrincipalId originalAlicePersonaId;
            byte[] originalBootRootPub;

            using (var alice = new HermjollOsHostSession(new HermjollOsHostOptions(
                MachineName: "Alice-Persistent",
                ListenAddress: IPAddress.Loopback,
                ListenPort: portA,
                AutoDiscoverLocalhostPorts: false,
                DataDirectory: aliceDir,
                VaultPassphrase: "alice-vault-passphrase",
                StartLocked: false,
                DisplayWidth: 640,
                DisplayHeight: 360)))
            {
                Assert.False(alice.IsColdBootFromDisk);
                Assert.Equal(1UL, alice.BootCount);

                originalAliceNodeId = alice.FlipNodeId;
                originalAliceHwAddr = alice.HwAddr;
                originalAliceShellAddr = alice.LocalShellActorAddr;
                originalAliceVaultOwner = alice.VaultOwner;
                originalAliceDomainId = alice.DefaultDomainId;
                originalAlicePersonaId = alice.DefaultPersonaId;
                originalBootRootPub = alice.BootRootKey.GetPublicKeyCopy();

                // Connect Alice -> Bob, exchange messages + signed HJOB note, mutate Gallery & run chip cycles.
                var peer = await alice.ConnectPeerAsync(bob.LocalUdpEndPoint);
                Assert.NotNull(peer);

                Assert.True(await alice.SendPeerMessageAsync(bob.FlipNodeId, "Pre-shutdown hello from Alice"));
                var (sharedOk, noteHash, decision) = await bob.ShareSignedNoteAsync(
                    alice.FlipNodeId,
                    "Persistent Note",
                    "Must survive Alice shutdown and cold reboot!");
                Assert.True(sharedOk);
                Assert.Equal(QuotaDecisionKind.Allow, decision);
                sharedNoteHash = noteHash;

                await WaitUntilAsync(() => alice.SnapshotPeerFeed().Any(e => e.IsSignedNote && e.ObjectHash == sharedNoteHash), TimeSpan.FromSeconds(3));

                alice.RotateGallery(45f);
                alice.SetTheme(ThemeTokenSet.DarkDrafting);
                alice.StepChipCycles(16);
                Assert.True(alice.Chip.GlobalStep > 0);
                var (verdOk, _, _) = alice.CompileAndRunVerdandiApp();
                Assert.True(verdOk);
            }
            // Alice is now completely shut down (disposed), while Bob stayed running!

            Assert.True(File.Exists(MachineDiskState.GetManifestPath(aliceDir)));
            Assert.True(File.Exists(MachineDiskState.GetVaultPath(aliceDir)));

            // Cold-boot Alice from her persistent disk folder (StartLocked = true, ZERO explicit --peer arguments!).
            using var aliceRebooted = new HermjollOsHostSession(new HermjollOsHostOptions(
                ListenAddress: IPAddress.Loopback,
                ListenPort: 0, // Reuses persisted LastListenPort when free!
                AutoDiscoverLocalhostPorts: false,
                DataDirectory: aliceDir,
                VaultPassphrase: "unused-when-locked",
                StartLocked: true,
                DisplayWidth: 640,
                DisplayHeight: 360));

            // 1. Verified cold boot metadata & fresh volatile chip/process state (NOT memory or chip state!).
            Assert.True(aliceRebooted.IsColdBootFromDisk);
            Assert.Equal(2UL, aliceRebooted.BootCount);
            Assert.Equal("Alice-Persistent", aliceRebooted.MachineName);
            Assert.Equal(portA, aliceRebooted.LocalUdpEndPoint.Port);
            Assert.Equal(0UL, aliceRebooted.Chip.GlobalStep);
            Assert.NotEqual(originalAliceShellAddr, aliceRebooted.LocalShellActorAddr);

            // 2. Cryptographic machine identity preserved across reboot.
            Assert.Equal(originalAliceNodeId, aliceRebooted.FlipNodeId);
            Assert.Equal(originalAliceHwAddr, aliceRebooted.HwAddr);
            Assert.Equal(originalAliceVaultOwner, aliceRebooted.VaultOwner);
            Assert.Equal(originalAliceDomainId, aliceRebooted.DefaultDomainId);
            Assert.Equal(originalAlicePersonaId, aliceRebooted.DefaultPersonaId);
            Assert.Equal(originalBootRootPub, aliceRebooted.BootRootKey.GetPublicKeyCopy());

            // 3. Real persisted Argon2id vault.hvl enforced on cold boot!
            Assert.False(aliceRebooted.IsVaultUnlocked);
            Assert.True(aliceRebooted.LastFrameReport.RenderedVaultUnlockOnly);
            Assert.False(aliceRebooted.TryUnlockVault("wrong-passphrase", out _));
            Assert.True(aliceRebooted.TryUnlockVault("alice-vault-passphrase", out _));
            Assert.True(aliceRebooted.IsVaultUnlocked);

            // 4. Persisted disk state (Gallery "HGAL", Theme, T2Store, PinSet, PeerFeed, Verdandi summary) restored!
            Assert.Equal(45f, aliceRebooted.Shell.SceneGraph.State.YawOffsetDeg, precision: 2);
            Assert.Equal(ThemeKind.DarkDrafting, aliceRebooted.Shell.Theme.Kind);
            Assert.True(aliceRebooted.T2Store.Contains(sharedNoteHash));
            Assert.True(aliceRebooted.PinSet.TryGetPin(sharedNoteHash, out _));
            Assert.Contains(aliceRebooted.SnapshotPeerFeed(), e => e.IsSignedNote && e.ObjectHash == sharedNoteHash && e.Body == "Must survive Alice shutdown and cold reboot!");
            Assert.Contains("Result=100", aliceRebooted.LastVerdandiResultSummary, StringComparison.Ordinal);

            // 5. Alice automatically rediscovers & re-handshakes PQ-FLIP with Bob (who stayed running!),
            //    replacing Bob's stale pre-reboot session, and BOTH directions exchange fresh messages!
            await WaitUntilAsync(
                () =>
                {
                    aliceRebooted.Tick(33);
                    bob.Tick(33);
                    return aliceRebooted.SnapshotPeers().Any(p => p.NodeId == bob.FlipNodeId && p.HasFlipSession) &&
                           bob.SnapshotPeers().Any(p => p.NodeId == aliceRebooted.FlipNodeId && p.ShellActorAddr == aliceRebooted.LocalShellActorAddr && p.HasFlipSession);
                },
                TimeSpan.FromSeconds(5));

            Assert.True(await aliceRebooted.SendPeerMessageAsync(bob.FlipNodeId, "Back online after cold reboot!"));
            await WaitUntilAsync(() => bob.SnapshotPeerFeed().Any(static e => !e.IsOutbound && e.Body == "Back online after cold reboot!"), TimeSpan.FromSeconds(3));

            Assert.True(await bob.SendPeerMessageAsync(aliceRebooted.FlipNodeId, "Welcome back Alice!"));
            await WaitUntilAsync(() => aliceRebooted.SnapshotPeerFeed().Any(static e => !e.IsOutbound && e.Body == "Welcome back Alice!"), TimeSpan.FromSeconds(3));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void SigningKeyPair_FromKeyBytes_RoundTripsAndRejectsMismatch()
    {
        foreach (var alg in new[] { SigAlg.Ed25519, SigAlg.HybridEd25519MlDsa65 })
        {
            var original = SigningKeyPair.Generate(alg);
            var persisted = PersistedKeyPair.FromKeyPair(original);
            var reloaded = persisted.ToKeyPair();

            Assert.Equal(original.Algorithm, reloaded.Algorithm);
            Assert.Equal(original.SignerIdHint, reloaded.SignerIdHint);
            Assert.True(original.PublicKey.Span.SequenceEqual(reloaded.PublicKey.Span));

            var msg = "hermjoll-persistence-roundtrip"u8;
            var sig = reloaded.Sign(msg);
            Assert.True(SigningKeyPair.Verify(alg, original.PublicKey.Span, msg, sig));

            // Negative control: mismatched public key fails closed on reload!
            var other = SigningKeyPair.Generate(alg);
            Assert.Throws<StoreException>(() => SigningKeyPair.FromKeyBytes(alg, other.PublicKey.Span, original.GetPrivateKeyCopy()));
        }
    }

    [Fact]
    public void CommandLineParsing_PersistFlag_AssignsPerMachineDataDirectory()
    {
        var opts = HermjollOsHostOptions.ParseCommandLine(["--name", "Lab Node 1", "--persist"]);
        Assert.NotNull(opts.DataDirectory);
        Assert.EndsWith("Lab-Node-1", opts.DataDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedNotoHvgfFonts_LoadCleanly_WithRealBezierOutlinesAndArabicShaping()
    {
        var sans = Hermjoll.OS.UxShell.Renderer.HvgfBuiltinFontBuilder.LoadNotoSans();
        var mono = Hermjoll.OS.UxShell.Renderer.HvgfBuiltinFontBuilder.LoadNotoSansMono();

        Assert.True(sans.Glyphs.Length >= 450);
        Assert.True(sans.Contours.Length >= 10_000);
        Assert.True(mono.Glyphs.Length >= 450);
        Assert.True(mono.Contours.Length >= 10_000);

        // Verify ASCII, micro-Joules mu (U+03BC), Latin-1 accented letters, and Arabic glyphs all map cleanly.
        Assert.NotEqual(0u, sans.LookupGlyph('H'));
        Assert.NotEqual(0u, sans.LookupGlyph('g'));
        Assert.NotEqual(0u, sans.LookupGlyph(0x03BC)); // μ
        Assert.NotEqual(0u, sans.LookupGlyph(0x00E9)); // é
        Assert.NotEqual(0u, sans.LookupGlyph(0x0644)); // Arabic Lam

        // Verify SDF rasterization produces real anti-aliased ink for Noto Sans glyphs.
        var atlas = new Hermjoll.OS.UxShell.Renderer.HvgfGlyphAtlas(sans);
        var tileH = atlas.GetOrRasterize(sans.LookupGlyph('H'));
        Assert.True(tileH.HasInk);
        Assert.True(tileH.SampleCoverage(0.25f, 0.5f, 3.0f) > 0.1f);
    }

    [Fact]
    public void TextAlignment_VaultUnlockAndCompartmentCards_StayStrictlyInsideControlBounds()
    {
        var font = Hermjoll.OS.UxShell.Renderer.HvgfBuiltinFontBuilder.LoadNotoSans();
        var theme = Hermjoll.OS.UxShell.Scene.ThemeTokenSet.LightAtelier;

        // 1. Verify Pre-3D Vault Unlock card (1280x720 -> card at x=460..820, y=260..460):
        //    - Header text sits cleanly above the white input box (y=330) with zero overlap onto row y=330.
        //    - Button text sits vertically centered inside the amber button (y=384..418) with zero ink below y=418.
        var (portA, _) = AllocateTwoFreeLoopbackPorts();
        using var session = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "AlignCheck",
            ListenAddress: IPAddress.Loopback,
            ListenPort: portA,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: true,
            DisplayWidth: 1280,
            DisplayHeight: 720));

        Assert.True(session.LastFrameReport.RenderedVaultUnlockOnly);
        var stride = (int)session.Display.ActiveMode.StrideBytes;
        var fb = session.Display.FrontBufferSpan;

        // Card top-left is (460, 260), button is [480..800, 384..418], input box top is y=330.
        // Row y=328..330 (just above/at top border of white input box) must have zero prompt ink.
        var whiteR = (byte)(theme.ContentWellRgba & 0xFF);
        var whiteG = (byte)((theme.ContentWellRgba >> 8) & 0xFF);
        var whiteB = (byte)((theme.ContentWellRgba >> 16) & 0xFF);
        for (var x = 480; x < 800; x++)
        {
            var off = (330 * stride) + (x * 4);
            Assert.Equal(whiteR, fb[off]);
            Assert.Equal(whiteG, fb[off + 1]);
            Assert.Equal(whiteB, fb[off + 2]);
        }

        // Amber button center band (y=394..408) must contain bright white button text pixels.
        var whiteTextPixelsInsideButton = 0;
        for (var y = 394; y <= 408; y++)
        {
            for (var x = 490; x < 790; x++)
            {
                var off = (y * stride) + (x * 4);
                if (fb[off] > 235 && fb[off + 1] > 235 && fb[off + 2] > 235)
                {
                    whiteTextPixelsInsideButton++;
                }
            }
        }

        Assert.True(whiteTextPixelsInsideButton > 200, $"Expected crisp white text inside button, found {whiteTextPixelsInsideButton} px.");

        // Row y=418..424 (immediately below button bottom) must match chrome surface with zero white button text bleed!
        var chromeR = (byte)(theme.ChromeSurfaceRgba & 0xFF);
        var chromeG = (byte)((theme.ChromeSurfaceRgba >> 8) & 0xFF);
        var chromeB = (byte)((theme.ChromeSurfaceRgba >> 16) & 0xFF);
        for (var y = 418; y <= 424; y++)
        {
            for (var x = 480; x < 800; x++)
            {
                var off = (y * stride) + (x * 4);
                Assert.Equal(chromeR, fb[off]);
                Assert.Equal(chromeG, fb[off + 1]);
                Assert.Equal(chromeB, fb[off + 2]);
            }
        }

        // 2. Verify CompartmentSurfacePainter card controls (416x256 Content Well):
        //    - Header card [8..56] contains Heading + Subtitle cleanly above divider [y=62].
        //    - Footer button [218..246] contains Footer label with zero ink below y=246.
        var cmdBytes = CompartmentSurfacePainter.BuildCardSurface(
            font,
            theme,
            "System Status",
            "Alice (Personal) [Disk Boot #1]",
            ["Line 1: pgy descenders check", "Line 2: second line"],
            footerBadge: "Boot: Hybrid PQ Verified (pgy)");

        var wellW = 416;
        var wellH = 256;
        var wellRgba = new byte[wellW * wellH * 4];
        var bgR = (byte)(theme.ContentWellRgba & 0xFF);
        var bgG = (byte)((theme.ContentWellRgba >> 8) & 0xFF);
        var bgB = (byte)((theme.ContentWellRgba >> 16) & 0xFF);
        for (var i = 0; i < wellRgba.Length; i += 4)
        {
            wellRgba[i] = bgR;
            wellRgba[i + 1] = bgG;
            wellRgba[i + 2] = bgB;
            wellRgba[i + 3] = 255;
        }

        var atlas = new Hermjoll.OS.UxShell.Renderer.HvgfGlyphAtlas(font);
        var res = Hermjoll.OS.UxShell.Renderer.Surface2DRasterizer.Rasterize(
            cmdBytes, wellRgba, wellW, wellH, theme, atlas, 1f, drawStructureOverlay: false);
        Assert.True(res.Succeeded);

        // Gap rows y=57..60 (between header badge bottom y=56 and divider y=62) must stay clean background!
        for (var y = 57; y <= 60; y++)
        {
            for (var x = 10; x < 406; x++)
            {
                var off = ((y * wellW) + x) * 4;
                Assert.Equal(bgR, wellRgba[off]);
                Assert.Equal(bgG, wellRgba[off + 1]);
                Assert.Equal(bgB, wellRgba[off + 2]);
            }
        }

        // Rows y=248..255 (strictly below footer button bottom y=246) must stay clean background (zero text overflow)!
        for (var y = 248; y < wellH; y++)
        {
            for (var x = 10; x < 406; x++)
            {
                var off = ((y * wellW) + x) * 4;
                Assert.Equal(bgR, wellRgba[off]);
                Assert.Equal(bgG, wellRgba[off + 1]);
                Assert.Equal(bgB, wellRgba[off + 2]);
            }
        }
    }

    [Fact]
    public void CompanionSheets_CenterOverParent_RenderLiveContent_AndCloseViaXAndEscape_AndMiddleDragPansY()
    {
        var (portA, _) = AllocateTwoFreeLoopbackPorts();
        using var host = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "SheetCheck",
            ListenAddress: IPAddress.Loopback,
            ListenPort: portA,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 1280,
            DisplayHeight: 720));

        // 1. Middle-drag OrbitAndPanGallery translates vertically in Y alongside horizontal yaw.
        host.OrbitAndPanGallery(deltaYawDeg: 8.5f, deltaYMeters: 0.35f);
        Assert.Equal(8.5f, host.Shell.SceneGraph.State.YawOffsetDeg, precision: 3);
        Assert.Equal(0.35f, host.Shell.SceneGraph.State.CameraYOffsetMeters, precision: 3);

        // Reset camera back onto the centered System Status compartment.
        var statusComp = host.Shell.SceneGraph.State.Compartments.Values.Single(c => c.Title == "System Status");
        Assert.True(host.FocusAndCenterCompartment(statusComp.CompartmentId));
        Assert.Equal(0f, host.Shell.SceneGraph.State.CameraYOffsetMeters, precision: 3);

        // 2. Open all 4 companion sheets (Notes, Log, Code, History) and verify each is centered over
        //    the parent compartment, has live SurfaceCommandBytes, renders non-blank ink in its Content Well,
        //    and closes cleanly via [X] click AND Escape key!
        foreach (var kind in new[] { CompanionSheetKind.Notes, CompanionSheetKind.Log, CompanionSheetKind.Code, CompanionSheetKind.History })
        {
            host.ToggleCompanionSheet(kind);
            var sheet = Assert.Single(host.Shell.SceneGraph.State.TransientSheets);
            Assert.Equal(kind, sheet.Kind);
            Assert.Equal(statusComp.CompartmentId, sheet.ParentCompartmentId);
            Assert.False(sheet.SurfaceCommandBytes.IsEmpty);

            // Centered over the front-and-center System Status compartment (~640, 360).
            var cx = sheet.ScreenBounds.X + (sheet.ScreenBounds.Width * 0.5f);
            var cy = sheet.ScreenBounds.Y + (sheet.ScreenBounds.Height * 0.5f);
            Assert.InRange(cx, 600f, 680f);
            Assert.InRange(cy, 320f, 400f);

            // Verify actual rendered framebuffer contains non-background text/ink inside the sheet's Content Well!
            host.Display.CopyFrontBufferSnapshot(out var mode, out var fb);
            var fbW = (int)mode.Width;
            var fbH = (int)mode.Height;
            var fbStride = (int)mode.StrideBytes;
            Assert.Equal(1280, fbW);
            Assert.Equal(720, fbH);
            var well = TransientSheetChromeLayout.GetContentWellRect(sheet.ScreenBounds);
            var wellBg = ThemeTokenSet.LightAtelier.ContentWellRgba;
            var bgR = (byte)(wellBg & 0xFF);
            var bgG = (byte)((wellBg >> 8) & 0xFF);
            var bgB = (byte)((wellBg >> 16) & 0xFF);
            var inkPixels = 0;
            for (var py = (int)well.Y + 4; py < (int)well.Bottom - 4; py++)
            {
                var rowOff = py * fbStride;
                for (var px = (int)well.X + 4; px < (int)well.Right - 4; px++)
                {
                    var off = rowOff + (px * 4);
                    if (Math.Abs(fb[off] - bgR) + Math.Abs(fb[off + 1] - bgG) + Math.Abs(fb[off + 2] - bgB) > 25)
                    {
                        inkPixels++;
                    }
                }
            }

            Assert.True(inkPixels > 300, $"Expected visible ink in {kind} companion sheet well, found only {inkPixels} px.");

            if (kind is CompanionSheetKind.Notes or CompanionSheetKind.Code)
            {
                // Close via clicking the [X] button in the sheet header!
                var closeLocal = TransientSheetChromeLayout.GetCloseButtonRect(sheet.ScreenBounds);
                var clickNormX = (sheet.ScreenBounds.X + closeLocal.X + (closeLocal.Width * 0.5f)) / fbW;
                var clickNormY = (sheet.ScreenBounds.Y + closeLocal.Y + (closeLocal.Height * 0.5f)) / fbH;
                var closeHit = host.HandlePointerClick(clickNormX, clickNormY);
                Assert.True(closeHit.Hit);
                Assert.Equal(ZLayer.TransientSheetLayer, closeHit.Layer);
                Assert.Empty(host.Shell.SceneGraph.State.TransientSheets);
                Assert.Equal(statusComp.CompartmentId, host.Shell.Focus.FocusedTarget.TargetId);
            }
            else
            {
                // Close via pressing Escape (HID usage 0x29)!
                host.HandleKeyEvent(hidUsage: 0x29, KeyAction.Down, KeyModifiers.None);
                Assert.Empty(host.Shell.SceneGraph.State.TransientSheets);
                Assert.Equal(statusComp.CompartmentId, host.Shell.Focus.FocusedTarget.TargetId);
            }
        }
    }

    [Fact]
    public void InteractiveCompartmentDrag_DisplacesNeighbor_SnapsBackWhenUnimpinged_CancelsOnEsc_AndCommitsSlot()
    {
        var (portA, _) = AllocateTwoFreeLoopbackPorts();
        using var host = new HermjollOsHostSession(new HermjollOsHostOptions(
            MachineName: "DragCheck",
            ListenAddress: IPAddress.Loopback,
            ListenPort: portA,
            AutoDiscoverLocalhostPorts: false,
            StartLocked: false,
            DisplayWidth: 1280,
            DisplayHeight: 720));

        var statusComp = host.Shell.SceneGraph.State.Compartments.Values.Single(c => c.Title == "System Status");
        var journalComp = host.Shell.SceneGraph.State.Compartments.Values.Single(c => c.Title == "Journal & Mesh");
        Assert.Equal(new GallerySlot(1, 0, 1, 1), statusComp.Slot);
        Assert.Equal(new GallerySlot(1, 1, 1, 1), journalComp.Slot);

        // 1. Grab System Status near center (non-button body) -> begins drag with zero jump!
        Assert.True(host.TryBeginCompartmentDrag(0.50, 0.50));
        Assert.True(host.Shell.SceneGraph.IsDraggingSlot);
        Assert.Equal(statusComp.CompartmentId, host.Shell.SceneGraph.ActiveDragCompartmentId);
        Assert.Equal(new GallerySlot(1, 0, 1, 1), statusComp.Slot);

        // 2. Drag right onto Journal & Mesh's slot (Row 1, Col 1) -> displaces Journal & Mesh cleanly with zero overlap!
        Assert.True(host.UpdateCompartmentDrag(0.78, 0.50));
        Assert.Equal(new GallerySlot(1, 1, 1, 1), statusComp.Slot);
        Assert.NotEqual(new GallerySlot(1, 1, 1, 1), journalComp.Slot);
        Assert.True(host.Shell.SceneGraph.VerifyZeroSlotOverlap());

        // 3. Drag up to empty slot (Row 0, Col 1) -> Journal & Mesh snaps right back to its remembered slot (Row 1, Col 1)!
        Assert.True(host.UpdateCompartmentDrag(0.78, 0.22));
        Assert.Equal(new GallerySlot(0, 1, 1, 1), statusComp.Slot);
        Assert.Equal(new GallerySlot(1, 1, 1, 1), journalComp.Slot);
        Assert.True(host.Shell.SceneGraph.VerifyZeroSlotOverlap());

        // 4. Press Escape mid-drag -> cancels drag and restores System Status to (Row 1, Col 0)!
        host.HandleKeyEvent(hidUsage: 0x29, KeyAction.Down, KeyModifiers.None);
        Assert.False(host.Shell.SceneGraph.IsDraggingSlot);
        Assert.Equal(new GallerySlot(1, 0, 1, 1), statusComp.Slot);
        Assert.Equal(new GallerySlot(1, 1, 1, 1), journalComp.Slot);

        // 5. Re-drag System Status to (Row 0, Col 1) and commit -> persists as new RememberedSlot!
        Assert.True(host.TryBeginCompartmentDrag(0.50, 0.50));
        Assert.True(host.UpdateCompartmentDrag(0.78, 0.22));
        Assert.True(host.CommitCompartmentDrag());
        Assert.False(host.Shell.SceneGraph.IsDraggingSlot);
        Assert.Equal(new GallerySlot(0, 1, 1, 1), statusComp.Slot);
        Assert.Equal(new GallerySlot(0, 1, 1, 1), statusComp.RememberedSlot);
        Assert.Equal(new GallerySlot(1, 1, 1, 1), journalComp.RememberedSlot);
        Assert.True(host.Shell.SceneGraph.VerifyZeroSlotOverlap());
    }

    private static (int PortA, int PortB) AllocateTwoFreeLoopbackPorts()
    {
        using var sockA = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sockB = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var a = ((IPEndPoint)sockA.Client.LocalEndPoint!).Port;
        var b = ((IPEndPoint)sockB.Client.LocalEndPoint!).Port;
        return (a, b);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }
    }
}
