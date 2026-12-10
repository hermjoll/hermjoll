using System.Net;
using Hermjoll.Desktop;
using Hermjoll.Network.CacheEngine.Cache;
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
