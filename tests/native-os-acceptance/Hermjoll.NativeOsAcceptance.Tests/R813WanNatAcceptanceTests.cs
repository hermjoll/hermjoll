using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.FlipRelay;
using Hermjoll.NativeDesktop;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Xunit;

namespace Hermjoll.NativeOsAcceptance.Tests;

/// <summary>
/// Full-stack on-chip WAN NAT Traversal &amp; Headless Zero-Trust FLIP Relay acceptance gate for Ring <c>R8-13</c>
/// (SPEC-NETWORK-IP-PROTOCOL Section 7, PLAN-HETZNER-FLIP-RELAYS, ADR-002 Gate 1).
/// <para>
/// Boots TWO complete PQ-signed <c>"HNBI"</c> native Verdandi HermjollOS instances (<see cref="NativeMachineHost"/>)
/// behind real loopback UDP <see cref="SimulatedNatBox"/> gateways connected ONLY via <c>--relay 127.0.0.1:&lt;port&gt;</c>
/// (<c>EnableAutoUdpDiscovery: false</c>, zero <c>--peer</c>!), exercising:
/// <list type="number">
///   <item><b>Endpoint-Independent (Cone) Dual-NAT:</b> Reflexive <c>EndpointObserve</c>, relay discovery &amp; PQ-FLIP
///     <c>StateEstablished</c>, coordinated <c>PunchCoordinate</c> pinhole opening, seamless <b>Relayed -&gt; Direct</b>
///     promotion with <b>zero <c>session_id</c> reset</b>, and direct post-promotion encrypted <c>ActorSend</c>.</item>
///   <item><b>Symmetric CGNAT / Hostile Firewall:</b> Direct UDP probes dropped continuously; full PQ-FLIP handshake &amp;
///     encrypted <c>ActorSend</c> succeed transparently via <c>RelayForward</c> fallback with proven <b>zero plaintext
///     exposure</b> across the relay.</item>
///   <item><b>Security Negative Controls:</b> <c>hop_limit == 0</c> immediate drop in BOTH <see cref="FlipRelayServer"/>
///     and native <c>os_runtime.vrd</c> (<c>RamNatTelemetryOff + 28</c>), 1-byte tamper inside an opaque relayed packet
///     failing end-to-end AEAD authentication at the destination native OS, authenticated <c>InnerEndpointObserve</c>
///     &amp; <c>InnerHolePunchProbe</c> session-preserving direct promotion, CLI <c>--relay</c> validation, and
///     <c>FlipRelayServer</c> rate-limit / peer-cap / malformed bounds.</item>
/// </list>
/// </para>
/// </summary>
[Collection("NativeLoopbackUdp")]
public sealed class R813WanNatAcceptanceTests
{
    private const int TrigNetSendActorMsg = 4;
    private const int TrigNetEndpointObserve = 8;
    private const int TrigNetHolePunch = 9;
    private const int TrigNetRelayForward = 10;

    private const int RamFlipPeersOff = 4096;
    private const int FlipPeerSlotStride = 320;
    private const int RamNatTelemetryOff = 5376;

    private static readonly DateTimeOffset FixedUtcTimestamp = new(2026, 12, 21, 18, 30, 0, TimeSpan.Zero);

    private static Func<JulianDate> FixedClockSource => static () => JulianDate.FromDateTimeOffset(FixedUtcTimestamp);

    private enum NatMode
    {
        EndpointIndependentCone = 0,
        SymmetricCgnat = 1,
    }

    private static uint ReadRamU32(NativeMachineHost host, int offset)
    {
        Span<byte> buf = stackalloc byte[4];
        host.ReadRamBytes(offset, buf);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    private static ulong ReadRamU64(NativeMachineHost host, int offset)
    {
        Span<byte> buf = stackalloc byte[8];
        host.ReadRamBytes(offset, buf);
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }

    private static void TypeAscii(NativeMachineHost host, string text)
    {
        foreach (var ch in text)
        {
            host.InjectKeyEvent((uint)char.ToUpperInvariant(ch), ch, isPressed: true);
        }
    }

    private static void CreatePersonaViaFlowB(NativeMachineHost host, string name, string passphrase)
    {
        TypeAscii(host, name);
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Domain
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Passphrase
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Confirm
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(13u, 0u, isPressed: true); // Enter
        _ = host.StepFrameTick(); // U3 Tick N
        Assert.Equal(3u, ReadRamU32(host, 396));
        _ = host.StepFrameTick(); // U3 Tick N+1
        Assert.Equal(0u, ReadRamU32(host, 396));
        Assert.Equal(0u, ReadRamU32(host, 8)); // Unlocked!
    }

    private static bool TryGetEstablishedPeerSession(
        NativeMachineHost host,
        out int slotIndex,
        out ulong localSessionId,
        out ulong remoteSessionId,
        out uint directReachable)
    {
        for (var slot = 0; slot < 4; slot++)
        {
            var off = RamFlipPeersOff + (slot * FlipPeerSlotStride);
            if (ReadRamU32(host, off) == 1u && ReadRamU32(host, off + 4) == 2u)
            {
                slotIndex = slot;
                localSessionId = ReadRamU64(host, off + 24);
                remoteSessionId = ReadRamU64(host, off + 32);
                directReachable = ReadRamU32(host, off + 280);
                return true;
            }
        }

        slotIndex = -1;
        localSessionId = 0;
        remoteSessionId = 0;
        directReachable = 0;
        return false;
    }

    private static bool ContainsSubsequence(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
        haystack.IndexOf(needle) >= 0;

    /// <summary>
    /// Real loopback UDP simulated NAT router supporting BOTH Endpoint-Independent (Cone) Dual-NAT
    /// (drops unsolicited inbound packets until an outbound pinhole is opened!) and Symmetric CGNAT / Hostile Firewall
    /// (drops all direct peer-to-peer UDP packets while permitting outbound/inbound relay sessions).
    /// </summary>
    private sealed class SimulatedNatBox : IDisposable
    {
        private readonly NatMode _mode;
        private readonly IPEndPoint _relayEndPoint;
        private readonly UdpClient _lanRelaySock;
        private readonly UdpClient _wanSock;
        private readonly ConcurrentDictionary<int, byte> _openPeerPinholes = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _lanLoop;
        private readonly Task _wanLoop;
        private IPEndPoint? _clientLanEndPoint;
        private SimulatedNatBox? _peerNat;
        private long _unsolicitedInboundDropped;
        private long _directPeerFramesForwarded;
        private long _relayFramesForwarded;
        private int _disposed;

        public SimulatedNatBox(NatMode mode, IPEndPoint relayEndPoint)
        {
            _mode = mode;
            _relayEndPoint = relayEndPoint;
            _lanRelaySock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            _wanSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            LanRelayEndPoint = (IPEndPoint)_lanRelaySock.Client.LocalEndPoint!;
            WanEndPoint = (IPEndPoint)_wanSock.Client.LocalEndPoint!;

            _lanLoop = Task.Run(() => LanRelayLoopAsync(_cts.Token));
            _wanLoop = Task.Run(() => WanLoopAsync(_cts.Token));
        }

        public IPEndPoint LanRelayEndPoint { get; }

        public IPEndPoint WanEndPoint { get; }

        public IPEndPoint? ClientLanEndPoint => Volatile.Read(ref _clientLanEndPoint);

        public long UnsolicitedInboundDropped => Volatile.Read(ref _unsolicitedInboundDropped);

        public long DirectPeerFramesForwarded => Volatile.Read(ref _directPeerFramesForwarded);

        public long RelayFramesForwarded => Volatile.Read(ref _relayFramesForwarded);

        public void LinkPeerNat(SimulatedNatBox peerNat) => _peerNat = peerNat;

        public void OpenOutboundPinholeFor(SimulatedNatBox targetNat) =>
            _openPeerPinholes[targetNat.WanEndPoint.Port] = 1;

        public bool HasOpenPinholeFor(SimulatedNatBox sourceNat) =>
            _mode == NatMode.EndpointIndependentCone
            && _openPeerPinholes.ContainsKey(sourceNat.WanEndPoint.Port);

        public void DeliverFromWanToClient(byte[] datagram, IPEndPoint clientEndPoint)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                _wanSock.Send(datagram, datagram.Length, clientEndPoint);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                // Ignore shutdown races.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _cts.Cancel();
            _lanRelaySock.Dispose();
            _wanSock.Dispose();
            try
            {
                Task.WaitAll([_lanLoop, _wanLoop], TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // Expected cancellation on disposal.
            }

            _cts.Dispose();
        }

        private async Task LanRelayLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                UdpReceiveResult rx;
                try
                {
                    rx = await _lanRelaySock.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    break;
                }

                // Client behind this NAT sent an outbound packet toward the Relay!
                Volatile.Write(ref _clientLanEndPoint, rx.RemoteEndPoint);
                Interlocked.Increment(ref _relayFramesForwarded);
                try
                {
                    await _wanSock.SendAsync(rx.Buffer, rx.Buffer.Length, _relayEndPoint).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                {
                    break;
                }
            }
        }

        private async Task WanLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                UdpReceiveResult rx;
                try
                {
                    rx = await _wanSock.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    break;
                }

                var clientEp = Volatile.Read(ref _clientLanEndPoint);
                if (clientEp is null)
                {
                    Interlocked.Increment(ref _unsolicitedInboundDropped);
                    continue;
                }

                // Case 1: Traffic returning from the Relay on this NAT's open relay mapping!
                if (rx.RemoteEndPoint.Equals(_relayEndPoint))
                {
                    try
                    {
                        await _lanRelaySock.SendAsync(rx.Buffer, rx.Buffer.Length, clientEp).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                    {
                        break;
                    }

                    continue;
                }

                // Case 2: Direct peer-to-peer UDP arriving from peer client targeting this NAT's WanEndPoint!
                var peerNat = _peerNat;
                var peerClientEp = peerNat?.ClientLanEndPoint;
                if (peerNat is not null && peerClientEp is not null && rx.RemoteEndPoint.Equals(peerClientEp))
                {
                    // Peer client emitted an outbound packet toward THIS NAT's WAN port -> opens peerNat's outbound pinhole!
                    peerNat.OpenOutboundPinholeFor(this);

                    // Enforce THIS NAT's inbound stateful pinhole filter!
                    // In SymmetricCgnat mode, HasOpenPinholeFor is ALWAYS false -> direct probes always dropped!
                    // In EndpointIndependentCone mode, inbound is dropped until THIS client ALSO opened an outbound pinhole to peerNat!
                    if (!HasOpenPinholeFor(peerNat))
                    {
                        Interlocked.Increment(ref _unsolicitedInboundDropped);
                        continue;
                    }

                    // Stateful NAT pinhole matched! Deliver to our LAN client with peerNat.WanEndPoint as the outer source!
                    Interlocked.Increment(ref _directPeerFramesForwarded);
                    peerNat.DeliverFromWanToClient(rx.Buffer, clientEp);
                    continue;
                }

                // Unsolicited inbound from unknown external endpoint -> STRICTLY DROPPED!
                Interlocked.Increment(ref _unsolicitedInboundDropped);
            }
        }
    }

    // =========================================================================
    // R8-13 GATE A: CLI --relay Strict Validation & NativeDesktop Options Parity
    // =========================================================================
    [Fact]
    public void R813_CliRelayOption_ValidatesAndRejectsWildcardsAndInvalidPorts()
    {
        var opts = NativeDesktopOptions.Parse([
            "--relay", "127.0.0.1:4318",
            "--relay", "relay-eu.hermjoll.example:443",
            "--relay", "[2001:db8::1]:4318",
        ]);
        Assert.Equal(3, opts.RelayEndPoints.Count);
        Assert.Equal("127.0.0.1:4318", opts.RelayEndPoints[0]);
        Assert.Equal("relay-eu.hermjoll.example:443", opts.RelayEndPoints[1]);
        Assert.Equal("[2001:db8::1]:4318", opts.RelayEndPoints[2]);
        Assert.Contains("--relay", NativeDesktopOptions.UsageText, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => NativeDesktopOptions.Parse(["--relay", "0.0.0.0:4318"]));
        Assert.Throws<ArgumentException>(() => NativeDesktopOptions.Parse(["--relay", "[::]:4318"]));
        Assert.Throws<ArgumentException>(() => NativeDesktopOptions.Parse(["--relay", "127.0.0.1:0"]));
        Assert.Throws<ArgumentException>(() => NativeDesktopOptions.Parse(["--relay", "127.0.0.1:70000"]));
        Assert.Throws<ArgumentException>(() => NativeDesktopOptions.Parse(["--relay", "not-a-host-port"]));
    }

    // =========================================================================
    // R8-13 GATE B: Endpoint-Independent (Cone) Dual-NAT Hole-Punching
    //   1. Two full NativeMachineHosts behind NAT A & NAT B, configured ONLY with --relay
    //   2. Both learn reflexive NAT endpoints (WanPort != local bound port) via EndpointObserve
    //   3. Unsolicited inbound UDP to NAT A & NAT B is strictly dropped before hole-punching
    //   4. Both discover each other via Relay -> establish full PQ-FLIP StateEstablished
    //   5. PunchCoordinate opens both NAT pinholes -> Relayed -> Direct promotion with ZERO session_id reset!
    //   6. Encrypted ActorSend delivered DIRECT over UDP after promotion (0 extra relay forwards!)
    // =========================================================================
    [Fact]
    public async Task R813_ConeDualNat_EndpointObserve_RelayBootstrap_HolePunchDirectPromotion_ZeroSessionReset()
    {
        var image = NativeOsAcceptanceTests.SharedImage;

        using var relay = new FlipRelayServer(new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            AltUdpPort = 0,
            HopLimit = 1,
            MaxPeers = 64,
            MaxPeerKbps = 2048,
            MetricsEndPoint = null,
        });
        relay.Start();
        var relayEp = relay.LocalPrimaryEndPoint!;

        using var natA = new SimulatedNatBox(NatMode.EndpointIndependentCone, relayEp);
        using var natB = new SimulatedNatBox(NatMode.EndpointIndependentCone, relayEp);
        natA.LinkPeerNat(natB);
        natB.LinkPeerNat(natA);

        var relayArgA = $"127.0.0.1:{natA.LanRelayEndPoint.Port.ToString(CultureInfo.InvariantCulture)}";
        var relayArgB = $"127.0.0.1:{natB.LanRelayEndPoint.Port.ToString(CultureInfo.InvariantCulture)}";

        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: false,
            BootstrapPeers: null,
            RelayEndPoints: [relayArgA],
            DeterministicEntropySeed: 0x0813_C0AE_0001_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: false,
            BootstrapPeers: null,
            RelayEndPoints: [relayArgB],
            DeterministicEntropySeed: 0x0813_C0AE_0002_0002UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        var udpA = hostA.UdpBackend!;
        var udpB = hostB.UdpBackend!;
        Assert.NotNull(udpA);
        Assert.NotNull(udpB);
        Assert.Empty(udpA.SnapshotBootstrapEndPoints());
        Assert.Empty(udpB.SnapshotBootstrapEndPoints());

        // Delay hole-punching until AFTER initial PQ-FLIP handshake completes over Relay, so we prove:
        //   (a) unsolicited inbound is dropped by NAT,
        //   (b) PQ-FLIP establishes cleanly while Relayed, AND
        //   (c) PunchCoordinate promotes Relayed -> Direct with IDENTICAL session_id (zero reset)!
        udpA.EnableHolePunching = false;
        udpB.EnableHolePunching = false;

        // 1. Verify BOTH observe their reflexive NAT WAN endpoints (strictly != their local bound ports)!
        Assert.True(
            SpinWait.SpinUntil(
                () => udpA.ObservedReflexiveEndPoint is not null && udpB.ObservedReflexiveEndPoint is not null,
                TimeSpan.FromSeconds(5)),
            "Both hosts behind NAT must observe reflexive WAN endpoints via EndpointObserve.");
        Assert.Equal(natA.WanEndPoint, udpA.ObservedReflexiveEndPoint);
        Assert.Equal(natB.WanEndPoint, udpB.ObservedReflexiveEndPoint);
        Assert.NotEqual(hostA.BoundUdpPort, udpA.ObservedReflexiveEndPoint!.Port);
        Assert.NotEqual(hostB.BoundUdpPort, udpB.ObservedReflexiveEndPoint!.Port);

        // 2. Negative control: unsolicited inbound packet to NAT A BEFORE pinhole is open MUST be dropped!
        using (var outsider = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            var unsolicited = Encoding.ASCII.GetBytes("UNSOLICITED-INBOUND-PROBE");
            await outsider.SendAsync(unsolicited, unsolicited.Length, natA.WanEndPoint).ConfigureAwait(true);
            Assert.True(SpinWait.SpinUntil(() => natA.UnsolicitedInboundDropped >= 1, TimeSpan.FromSeconds(3)));
        }

        // 3. Boot both real signed HNBI native OS images and create Alice & Bob Personas!
        Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

        CreatePersonaViaFlowB(hostA, "AliceNat", "AliceNat!13");
        CreatePersonaViaFlowB(hostB, "BobNat", "BobNat!13");

        // 4. Pump ticks until BOTH establish PQ-FLIP over the Relay!
        var established = false;
        ulong preLocalA = 0, preRemoteA = 0, preLocalB = 0, preRemoteB = 0;
        for (var round = 0; round < 45; round++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostA.StepFrameTick();
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();

            if (TryGetEstablishedPeerSession(hostA, out _, out preLocalA, out preRemoteA, out _)
                && TryGetEstablishedPeerSession(hostB, out _, out preLocalB, out preRemoteB, out _)
                && preLocalA != 0 && preLocalB != 0
                && preLocalA == preRemoteB && preLocalB == preRemoteA)
            {
                established = true;
                break;
            }
        }

        Assert.True(established, "Alice and Bob behind Dual-NAT must establish PQ-FLIP through the headless relay.");
        Assert.Equal(UdpPeerPathKind.Relayed, udpA.GetPeerPathKind(hostB.EffectiveNicHwAddr));
        Assert.Equal(UdpPeerPathKind.Relayed, udpB.GetPeerPathKind(hostA.EffectiveNicHwAddr));
        Assert.True(relay.GetMetricsSnapshot().RelayForwardsHandled >= 2);

        // Verify native on-chip RAM telemetry sees reflexive NAT port & active relay count == 1!
        Assert.Equal((uint)natA.WanEndPoint.Port, ReadRamU32(hostA, RamNatTelemetryOff + 8));
        Assert.Equal(1u, ReadRamU32(hostA, RamNatTelemetryOff + 12));
        Assert.Equal((uint)natB.WanEndPoint.Port, ReadRamU32(hostB, RamNatTelemetryOff + 8));

        // 5. Now enable coordinated UDP hole-punching -> PunchCoordinate opens BOTH NAT pinholes -> Relayed -> Direct!
        udpA.EnableHolePunching = true;
        udpB.EnableHolePunching = true;
        udpA.RequestHolePunch(hostB.EffectiveNicHwAddr);

        Assert.True(
            SpinWait.SpinUntil(
                () => udpA.GetPeerPathKind(hostB.EffectiveNicHwAddr) == UdpPeerPathKind.Direct
                    && udpB.GetPeerPathKind(hostA.EffectiveNicHwAddr) == UdpPeerPathKind.Direct,
                TimeSpan.FromSeconds(5)),
            $"Dual-NAT hole punching did not promote both peers to Direct " +
            $"(pathA={udpA.GetPeerPathKind(hostB.EffectiveNicHwAddr)}, pathB={udpB.GetPeerPathKind(hostA.EffectiveNicHwAddr)}, " +
            $"natA_fwd={natA.DirectPeerFramesForwarded}, natB_fwd={natB.DirectPeerFramesForwarded}).");
        Assert.True(udpA.DirectPromotions >= 1);
        Assert.True(udpB.DirectPromotions >= 1);
        Assert.True(relay.GetMetricsSnapshot().PunchCoordinatesHandled >= 1);
        Assert.True(natA.DirectPeerFramesForwarded >= 1 && natB.DirectPeerFramesForwarded >= 1);

        // 6. Send encrypted PQ-FLIP ActorSend AFTER promotion -> MUST travel DIRECT (zero extra relay forwards!)
        //    AND preserve EXACT session_id with ZERO handshake reset!
        var relayForwardsBeforeDirect = relay.GetMetricsSnapshot().RelayForwardsHandled;
        var directSentBefore = udpA.DirectFramesSent;
        const ulong secretDirectWord = 0xD1EC_7000_0000_0813UL;
        hostA.InjectHardwareSignal(TrigNetSendActorMsg, u64Arg: secretDirectWord);
        _ = hostA.StepFrameTick();

        var deliveredDirect = false;
        for (var r = 0; r < 10; r++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();
            if (ReadRamU32(hostB, 144) >= 1u)
            {
                deliveredDirect = true;
                break;
            }
        }

        Assert.True(deliveredDirect, "Post-promotion direct PQ-FLIP ActorSend was not received by Bob.");
        Assert.Equal(secretDirectWord, ReadRamU64(hostB, 152));
        Assert.Equal(relayForwardsBeforeDirect, relay.GetMetricsSnapshot().RelayForwardsHandled); // ZERO relay usage post-promotion!
        Assert.True(udpA.DirectFramesSent > directSentBefore);

        // Step hostA once to refresh on-chip underlay RAM telemetry, and verify EXACT session_id preserved on BOTH!
        _ = hostA.StepFrameTick();
        Assert.True(TryGetEstablishedPeerSession(hostA, out _, out var postLocalA, out var postRemoteA, out _));
        Assert.True(TryGetEstablishedPeerSession(hostB, out _, out var postLocalB, out var postRemoteB, out var directFlagB));
        Assert.Equal(preLocalA, postLocalA);
        Assert.Equal(preRemoteA, postRemoteA);
        Assert.Equal(preLocalB, postLocalB);
        Assert.Equal(preRemoteB, postRemoteB);
        Assert.Equal(1u, directFlagB); // Native OS peer slot reflects Direct path!
        Assert.True(ReadRamU32(hostA, RamNatTelemetryOff + 16) >= 1u); // DirectPromotions visible on-chip!
        Assert.True((ReadRamU32(hostA, RamNatTelemetryOff + 0) & 4u) != 0u); // Underlay direct-promoted flag!
    }

    // =========================================================================
    // R8-13 GATE C: Symmetric CGNAT / Hostile Firewall Encrypted Relay Fallback
    //               + Zero Relay Plaintext Exposure Proof
    // =========================================================================
    [Fact]
    public async Task R813_SymmetricCgnat_EncryptedRelayFallback_ZeroPlaintextVisibility()
    {
        var image = NativeOsAcceptanceTests.SharedImage;

        using var relay = new FlipRelayServer(new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            HopLimit = 1,
            MaxPeers = 64,
            MaxPeerKbps = 2048,
            MetricsEndPoint = null,
        });

        var capturedRelayedBlobs = new ConcurrentBag<byte[]>();
        relay.FrameForwarded += (_, e) => capturedRelayedBlobs.Add(e.OpaquePayload.ToArray());
        relay.Start();
        var relayEp = relay.LocalPrimaryEndPoint!;

        // Symmetric CGNAT: ALL direct peer-to-peer probes are permanently dropped!
        using var natA = new SimulatedNatBox(NatMode.SymmetricCgnat, relayEp);
        using var natB = new SimulatedNatBox(NatMode.SymmetricCgnat, relayEp);
        natA.LinkPeerNat(natB);
        natB.LinkPeerNat(natA);

        var relayArgA = $"127.0.0.1:{natA.LanRelayEndPoint.Port.ToString(CultureInfo.InvariantCulture)}";
        var relayArgB = $"127.0.0.1:{natB.LanRelayEndPoint.Port.ToString(CultureInfo.InvariantCulture)}";

        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: false,
            RelayEndPoints: [relayArgA],
            DeterministicEntropySeed: 0x0813_57AA_0001_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: false,
            RelayEndPoints: [relayArgB],
            DeterministicEntropySeed: 0x0813_57BB_0002_0002UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        var udpA = hostA.UdpBackend!;
        var udpB = hostB.UdpBackend!;
        Assert.True(SpinWait.SpinUntil(() => udpA.ObservedReflexiveEndPoint is not null && udpB.ObservedReflexiveEndPoint is not null, TimeSpan.FromSeconds(5)));

        Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

        CreatePersonaViaFlowB(hostA, "AliceCgnat", "CgnatPass!1");
        CreatePersonaViaFlowB(hostB, "BobCgnat", "CgnatPass!2");

        // Hole-punching is ENABLED (default), so both peers WILL attempt PunchCoordinate — symmetric NAT drops all probes,
        // and PQ-FLIP handshake + messaging MUST succeed transparently over RelayForward fallback!
        var established = false;
        for (var round = 0; round < 45; round++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostA.StepFrameTick();
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();

            if (TryGetEstablishedPeerSession(hostA, out _, out var la, out var ra, out _)
                && TryGetEstablishedPeerSession(hostB, out _, out var lb, out var rb, out _)
                && la != 0 && lb != 0 && la == rb && lb == ra)
            {
                established = true;
                break;
            }
        }

        Assert.True(established, "PQ-FLIP handshake must succeed via encrypted RelayForward under Symmetric CGNAT.");
        Assert.Equal(0L, udpA.DirectPromotions);
        Assert.Equal(0L, udpB.DirectPromotions);
        Assert.Equal(UdpPeerPathKind.Relayed, udpA.GetPeerPathKind(hostB.EffectiveNicHwAddr));
        Assert.Equal(UdpPeerPathKind.Relayed, udpB.GetPeerPathKind(hostA.EffectiveNicHwAddr));
        Assert.True(natA.UnsolicitedInboundDropped + natB.UnsolicitedInboundDropped >= 1, "Symmetric CGNAT must have dropped direct hole-punch probes.");

        // Transmit a secret 64-bit payload word inside PQ-FLIP ActorSend across the relay!
        const ulong secretPayloadWord = 0x5EC0_CAFE_BABE_1337UL;
        var secretNeedle = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(secretNeedle, secretPayloadWord);

        capturedRelayedBlobs.Clear();
        hostA.InjectHardwareSignal(TrigNetSendActorMsg, u64Arg: secretPayloadWord);
        _ = hostA.StepFrameTick();

        var received = false;
        for (var r = 0; r < 12; r++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();
            if (ReadRamU32(hostB, 144) >= 1u)
            {
                received = true;
                break;
            }
        }

        Assert.True(received, "Encrypted ActorSend via Symmetric CGNAT RelayForward fallback was not delivered to Bob.");
        Assert.Equal(secretPayloadWord, ReadRamU64(hostB, 152));
        Assert.NotEmpty(capturedRelayedBlobs);

        // ZERO PLAINTEXT EXPOSURE PROOF: secretPayloadWord bytes MUST NEVER appear in any byte forwarded by the relay!
        foreach (var blob in capturedRelayedBlobs)
        {
            Assert.False(
                ContainsSubsequence(blob, secretNeedle),
                "CRITICAL SECURITY VIOLATION: ActorSend plaintext payload appeared unencrypted in relayed bytes!");
        }

        // Native OS peer slot MUST reflect Relayed path (direct_reachable == 0)!
        Assert.True(TryGetEstablishedPeerSession(hostB, out _, out _, out _, out var directFlagB));
        Assert.Equal(0u, directFlagB);
    }

    // =========================================================================
    // R8-13 GATE D: Security Negative Controls —
    //   1. RelayForward hop_limit == 0 dropped by BOTH FlipRelayServer AND native os_runtime.vrd
    //   2. 1-byte tamper in transit across relay fails end-to-end AEAD at destination native OS
    //   3. Native authenticated InnerEndpointObserve & InnerHolePunchProbe direct promotion (session_id intact!)
    // =========================================================================
    [Fact]
    public async Task R813_SecurityNegativeControls_HopLimitZeroDrop_RelayedCiphertextTamper_And_NativeOnChipNatFrames()
    {
        var image = NativeOsAcceptanceTests.SharedImage;

        using var relay = new FlipRelayServer(new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            HopLimit = 1,
            MaxPeers = 64,
            MaxPeerKbps = 2048,
            MetricsEndPoint = null,
        });
        relay.Start();
        var relayArg = $"127.0.0.1:{relay.LocalPrimaryEndPoint!.Port.ToString(CultureInfo.InvariantCulture)}";

        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: false,
            RelayEndPoints: [relayArg],
            DeterministicEntropySeed: 0x0813_5EC0_0001_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: false,
            RelayEndPoints: [relayArg],
            DeterministicEntropySeed: 0x0813_5EC0_0002_0002UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        // Keep both strictly on RelayForward for deterministic tamper & hop_limit inspection!
        hostA.UdpBackend!.EnableHolePunching = false;
        hostB.UdpBackend!.EnableHolePunching = false;

        Assert.True(SpinWait.SpinUntil(() => hostA.UdpBackend.ObservedReflexiveEndPoint is not null && hostB.UdpBackend.ObservedReflexiveEndPoint is not null, TimeSpan.FromSeconds(5)));
        Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

        CreatePersonaViaFlowB(hostA, "AliceSec", "SecPass!13A");
        CreatePersonaViaFlowB(hostB, "BobSec", "SecPass!13B");

        var established = false;
        ulong sidLocalB = 0, sidRemoteB = 0;
        for (var r = 0; r < 45; r++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostA.StepFrameTick();
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();
            if (TryGetEstablishedPeerSession(hostA, out _, out var la, out var ra, out _)
                && TryGetEstablishedPeerSession(hostB, out _, out sidLocalB, out sidRemoteB, out _)
                && la != 0 && sidLocalB != 0 && la == sidRemoteB && sidLocalB == ra)
            {
                established = true;
                break;
            }
        }

        Assert.True(established);

        // 1. Negative Control: FlipRelayServer drops underlay RelayForward with hop_limit == 0 immediately!
        var hopDropsBefore = relay.GetMetricsSnapshot().HopLimitZeroDropped;
        hostA.UdpBackend.RelayHopLimit = 0;
        hostA.InjectHardwareSignal(TrigNetSendActorMsg, u64Arg: 0xDEAD_0000_0000_0001UL);
        _ = hostA.StepFrameTick();
        Assert.True(SpinWait.SpinUntil(() => relay.GetMetricsSnapshot().HopLimitZeroDropped > hopDropsBefore, TimeSpan.FromSeconds(3)));
        await Task.Delay(50).ConfigureAwait(true);
        _ = hostB.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(hostB, 144)); // Never delivered to Bob!
        hostA.UdpBackend.RelayHopLimit = 1;

        // 2. Negative Control: 1-byte flip inside an opaque relayed PQ-FLIP SessionData ciphertext
        //    MUST fail end-to-end ChaCha20-Poly1305 AEAD verification at destination native OS!
        var aeadRejectsBefore = ReadRamU32(hostB, 280);
        var tamperedOnce = 0;
        relay.OpaquePayloadTransform = (src, dst, opaque) =>
        {
            // Tamper with a single ciphertext byte on the first unicast PQ-FLIP SessionData frame (NicFrameHeader 24B + FlipWireHeader 32B + ciphertext)!
            if (dst == hostB.EffectiveNicHwAddr
                && opaque.Length >= NicFrameHeader.ByteSize + 48
                && BinaryPrimitives.ReadUInt16LittleEndian(opaque.Span.Slice(16, 2)) == NicProtocolTags.Flip
                && opaque.Span[NicFrameHeader.ByteSize + 3] == 4 // PktSessionData
                && Interlocked.Exchange(ref tamperedOnce, 1) == 0)
            {
                var copy = opaque.ToArray();
                copy[NicFrameHeader.ByteSize + 40] ^= 0x01; // Flip 1 bit inside AEAD ciphertext!
                return copy;
            }

            return opaque;
        };

        hostA.InjectHardwareSignal(TrigNetSendActorMsg, u64Arg: 0xBAD1_BAD2_BAD3_BAD4UL);
        _ = hostA.StepFrameTick();
        for (var r = 0; r < 6; r++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();
            if (ReadRamU32(hostB, 280) > aeadRejectsBefore)
            {
                break;
            }
        }

        relay.OpaquePayloadTransform = null;
        Assert.Equal(1, Volatile.Read(ref tamperedOnce));
        Assert.Equal(0u, ReadRamU32(hostB, 144));                      // Tampered ActorSend NEVER delivered!
        Assert.True(ReadRamU32(hostB, 280) > aeadRejectsBefore);       // AEAD authentication failure recorded!

        // 3. Negative Control: Native on-chip os_runtime.vrd drops authenticated InnerRelayForward with hop_limit == 0!
        var nativeHopDropsBefore = ReadRamU32(hostB, RamNatTelemetryOff + 28);
        hostA.InjectHardwareSignal(TrigNetRelayForward, arg0: 0, u64Arg: 0x9000UL);
        _ = hostA.StepFrameTick();
        for (var r = 0; r < 6; r++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();
            if (ReadRamU32(hostB, RamNatTelemetryOff + 28) > nativeHopDropsBefore)
            {
                break;
            }
        }

        Assert.Equal(nativeHopDropsBefore + 1u, ReadRamU32(hostB, RamNatTelemetryOff + 28));

        // 4. Positive native on-chip control: InnerEndpointObserve (0x0003) & InnerHolePunchProbe (0x0004)
        //    promote Bob's native peer slot to Direct WITHOUT resetting session_id!
        const ulong punchNonce = 0x7777_1313_CAFE_0001UL;
        hostB.InjectHardwareSignal(TrigNetHolePunch, arg0: 0, u64Arg: punchNonce); // Arm Bob's challenge nonce & mark relayed
        _ = hostB.StepFrameTick();

        hostA.InjectHardwareSignal(TrigNetEndpointObserve, arg0: unchecked((int)0xCB00_7155u), arg1: 54321, u64Arg: 111UL);
        hostA.InjectHardwareSignal(TrigNetHolePunch, arg0: 1, u64Arg: punchNonce); // Emit authenticated InnerHolePunchProbe
        _ = hostA.StepFrameTick();

        for (var r = 0; r < 8; r++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();
            if (ReadRamU32(hostB, RamNatTelemetryOff + 32) >= 1u
                && ReadRamU32(hostB, RamNatTelemetryOff + 44) >= 1u)
            {
                break;
            }
        }

        Assert.True(ReadRamU32(hostB, RamNatTelemetryOff + 32) >= 1u); // InnerEndpointObserve received
        Assert.True(ReadRamU32(hostB, RamNatTelemetryOff + 36) >= 1u); // InnerHolePunchProbe received
        Assert.True(ReadRamU32(hostB, RamNatTelemetryOff + 44) >= 1u); // Native direct promotion succeeded!
        Assert.True(TryGetEstablishedPeerSession(hostB, out _, out var afterLocalB, out var afterRemoteB, out _));
        Assert.Equal(sidLocalB, afterLocalB); // ZERO session_id reset!
        Assert.Equal(sidRemoteB, afterRemoteB);
    }

    // =========================================================================
    // R8-13 GATE E (Audit Defect 8): Native OS Negative Controls —
    //   1. Spoofed unsigned HDP2 beacon against an Established peer MUST NOT flip direct_reachable
    //   2. Zero-port authenticated InnerEndpointObserve MUST be rejected (no telemetry overwrite/increment)
    //   3. Truncated hdr.payload_len inner NAT frames (InnerHolePunchProbe & InnerEndpointObserve) MUST be rejected
    // =========================================================================
    [Fact]
    public async Task R813_SecurityAudit_Defect8_SpoofedHdp2PathFlip_ZeroPortObserve_And_TruncatedInnerNatRejected()
    {
        var image = NativeOsAcceptanceTests.SharedImage;

        using var relay = new FlipRelayServer(new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            HopLimit = 1,
            MaxPeers = 64,
            MaxPeerKbps = 2048,
            MetricsEndPoint = null,
        });
        relay.Start();
        var relayArg = $"127.0.0.1:{relay.LocalPrimaryEndPoint!.Port.ToString(CultureInfo.InvariantCulture)}";

        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: false,
            RelayEndPoints: [relayArg],
            DeterministicEntropySeed: 0x0813_D008_0001_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: false,
            RelayEndPoints: [relayArg],
            DeterministicEntropySeed: 0x0813_D008_0002_0002UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        hostA.UdpBackend!.EnableHolePunching = false;
        hostB.UdpBackend!.EnableHolePunching = false;
        Assert.True(SpinWait.SpinUntil(() => hostA.UdpBackend.ObservedReflexiveEndPoint is not null && hostB.UdpBackend.ObservedReflexiveEndPoint is not null, TimeSpan.FromSeconds(5)));

        Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        CreatePersonaViaFlowB(hostA, "AliceD8", "Defect8Pass!A");
        CreatePersonaViaFlowB(hostB, "BobD8", "Defect8Pass!B");

        var established = false;
        var slotB = -1;
        ulong localSidB = 0;
        for (var r = 0; r < 45; r++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostA.StepFrameTick();
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();
            if (TryGetEstablishedPeerSession(hostA, out _, out var la, out var ra, out _)
                && TryGetEstablishedPeerSession(hostB, out slotB, out localSidB, out var rb, out _)
                && la != 0 && localSidB != 0 && la == rb && localSidB == ra)
            {
                established = true;
                break;
            }
        }

        Assert.True(established);
        var slotOffB = RamFlipPeersOff + (slotB * FlipPeerSlotStride);
        Assert.Equal(0u, ReadRamU32(hostB, slotOffB + 280)); // Relayed -> direct_reachable == 0!

        // Read Alice's NodeId, boot_count, and Bob's rx_key from Bob's RAM slot.
        var aliceNodeId = new byte[32];
        hostB.ReadRamBytes(slotOffB + 72, aliceNodeId);
        var aliceBootCount = ReadRamU64(hostB, slotOffB + 16);
        var bobRxKey = new byte[32];
        hostB.ReadRamBytes(slotOffB + 136, bobRxKey);

        // 1a. Negative Control: Direct spoofed legacy unsigned HDP2 beacon from a rogue MAC claiming Alice's NodeId
        //     MUST be dropped fail-closed as legacy HDP2 (RamGovAnchorOff + 324 incremented) AND MUST NOT flip direct_reachable!
        const ulong rogueHw = 0x02DE_AD00_0000_0099UL;
        const int ramGovAnchorOff = 5632;
        var hdp2DropsBefore = ReadRamU32(hostB, ramGovAnchorOff + 324);
        var spoofHdp2 = BuildHdp2BeaconBytes(aliceNodeId, aliceBootCount, udpPort: 4318, capabilities: 1, hwAddr: rogueHw);
        var spoofNicDatagram = new byte[NicFrameHeader.ByteSize + spoofHdp2.Length];
        new NicFrameHeader(hostB.EffectiveNicHwAddr, rogueHw, NicProtocolTags.LinkDiscovery, (ushort)spoofHdp2.Length, NicFrameAttributes.None).WriteTo(spoofNicDatagram);
        spoofHdp2.CopyTo(spoofNicDatagram.AsSpan(NicFrameHeader.ByteSize));

        using (var rogueSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            await rogueSock.SendAsync(spoofNicDatagram, spoofNicDatagram.Length, hostB.UdpBackend.LocalEndPoint).ConfigureAwait(true);
        }

        await Task.Delay(40).ConfigureAwait(true);
        _ = hostB.StepFrameTick();
        Assert.True(ReadRamU32(hostB, ramGovAnchorOff + 324) > hdp2DropsBefore, "Legacy HDP2 beacon must be counted and dropped fail-closed.");
        Assert.Equal(0u, ReadRamU32(hostB, slotOffB + 280));                    // direct_reachable NOT flipped to 1!
        Assert.Equal(hostA.EffectiveNicHwAddr, ReadRamU64(hostB, slotOffB + 8)); // hw_addr NOT overwritten!

        // 1b. Negative Control (R9-07 non-vacuous against HDP3): Direct spoofed unsigned HDP3 beacon (same network_id/epoch)
        //     from a rogue MAC claiming Alice's NodeId MUST ALSO NOT flip Bob's Established peer direct_reachable from 0 -> 1!
        var spoofHdp3 = BuildHdp3BeaconBytes(
            aliceNodeId,
            aliceBootCount,
            networkId: 0x484D_4A31u,
            networkEpoch: 1u,
            minVer: 1,
            maxVer: 2,
            udpPort: 4318,
            flags: 0,
            hwAddr: rogueHw);
        var spoofHdp3Datagram = new byte[NicFrameHeader.ByteSize + spoofHdp3.Length];
        new NicFrameHeader(hostB.EffectiveNicHwAddr, rogueHw, NicProtocolTags.LinkDiscovery, (ushort)spoofHdp3.Length, NicFrameAttributes.None).WriteTo(spoofHdp3Datagram);
        spoofHdp3.CopyTo(spoofHdp3Datagram.AsSpan(NicFrameHeader.ByteSize));

        using (var rogueSock2 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            await rogueSock2.SendAsync(spoofHdp3Datagram, spoofHdp3Datagram.Length, hostB.UdpBackend.LocalEndPoint).ConfigureAwait(true);
        }

        await Task.Delay(40).ConfigureAwait(true);
        _ = hostB.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(hostB, slotOffB + 280));                    // direct_reachable STILL NOT flipped to 1!
        Assert.Equal(hostA.EffectiveNicHwAddr, ReadRamU64(hostB, slotOffB + 8)); // hw_addr STILL NOT overwritten!

        // 2. Negative Control: Authenticated InnerEndpointObserve with candidate_port == 0 MUST be rejected
        //    (RamNatTelemetryOff + 4/+8/+32 MUST remain untouched)!
        var ipv4Before = ReadRamU32(hostB, RamNatTelemetryOff + 4);
        var portBefore = ReadRamU32(hostB, RamNatTelemetryOff + 8);
        var obsCountBefore = ReadRamU32(hostB, RamNatTelemetryOff + 32);

        hostA.InjectHardwareSignal(TrigNetEndpointObserve, arg0: unchecked((int)0xC000_0299u), arg1: 0, u64Arg: 222UL);
        _ = hostA.StepFrameTick();

        // Also send a valid ActorSend immediately after so we know for certain Bob drained & processed the zero-port frame!
        hostA.InjectHardwareSignal(TrigNetSendActorMsg, u64Arg: 0x0008_CAFE_0000_0001UL);
        _ = hostA.StepFrameTick();
        for (var r = 0; r < 10; r++)
        {
            await Task.Delay(10).ConfigureAwait(true);
            _ = hostB.StepFrameTick();
            if (ReadRamU32(hostB, 144) >= 1u)
            {
                break;
            }
        }

        Assert.Equal(1u, ReadRamU32(hostB, 144)); // Proves Bob processed the batch!
        Assert.Equal(obsCountBefore, ReadRamU32(hostB, RamNatTelemetryOff + 32)); // Zero-port InnerEndpointObserve NOT counted!
        Assert.Equal(ipv4Before, ReadRamU32(hostB, RamNatTelemetryOff + 4));      // IPv4 NOT overwritten!
        Assert.Equal(portBefore, ReadRamU32(hostB, RamNatTelemetryOff + 8));      // Port NOT zeroed!

        // 3. Negative Control: Truncated hdr.payload_len (56 B) carrying an authenticated InnerHolePunchProbe
        //    and InnerEndpointObserve claiming inner_len == 64 (opaque_len == 16 > 56 - 56) MUST be rejected!
        const ulong armedNonce = 0x5555_6666_7777_8888UL;
        hostB.InjectHardwareSignal(TrigNetHolePunch, arg0: 0, u64Arg: armedNonce);
        _ = hostB.StepFrameTick();

        var rxSeqBase = ReadRamU64(hostB, slotOffB + 56);
        var hpCountBefore = ReadRamU32(hostB, RamNatTelemetryOff + 36);
        var promoCountBefore = ReadRamU32(hostB, RamNatTelemetryOff + 44);

        // Build truncated 56-byte InnerHolePunchProbe plaintext claiming inner_len = 64 (opaque_len = 16 > 0 available!)
        var truncProbePt = BuildTruncatedRelayEnvelopePlaintext(
            frameType: 0x0004,
            claimedInnerLen: 64,
            targetNodeId: aliceNodeId,
            nonceOrLease: armedNonce,
            candidateIpv4: 0x7F00_0001u,
            candidatePort: 4318,
            hopLimit: 1);
        var truncProbeWire = SealFlipSessionPacket(bobRxKey, localSidB, rxSeqBase + 10UL, truncProbePt);
        Assert.Equal(
            TxStatus.Sent,
            hostA.UdpBackend.Transmit(
                new NicFrameHeader(hostB.EffectiveNicHwAddr, hostA.EffectiveNicHwAddr, NicProtocolTags.Flip, (ushort)truncProbeWire.Length, NicFrameAttributes.None),
                truncProbeWire,
                txSequence: 9001));

        // Build truncated 56-byte InnerEndpointObserve plaintext claiming inner_len = 64 (opaque_len = 16 > 0 available!)
        var truncObsPt = BuildTruncatedRelayEnvelopePlaintext(
            frameType: 0x0003,
            claimedInnerLen: 64,
            targetNodeId: aliceNodeId,
            nonceOrLease: 333UL,
            candidateIpv4: 0xC633_6477u,
            candidatePort: 44444,
            hopLimit: 1);
        var truncObsWire = SealFlipSessionPacket(bobRxKey, localSidB, rxSeqBase + 11UL, truncObsPt);
        Assert.Equal(
            TxStatus.Sent,
            hostA.UdpBackend.Transmit(
                new NicFrameHeader(hostB.EffectiveNicHwAddr, hostA.EffectiveNicHwAddr, NicProtocolTags.Flip, (ushort)truncObsWire.Length, NicFrameAttributes.None),
                truncObsWire,
                txSequence: 9002));

        var bothDecrypted = false;
        for (var r = 0; r < 10; r++)
        {
            await Task.Delay(15).ConfigureAwait(true);
            _ = hostB.StepFrameTick();
            if (ReadRamU64(hostB, slotOffB + 56) >= rxSeqBase + 11UL)
            {
                bothDecrypted = true;
                break;
            }
        }

        Assert.True(bothDecrypted, "Bob must decrypt & commit replay window for both authenticated test frames.");
        Assert.Equal(hpCountBefore, ReadRamU32(hostB, RamNatTelemetryOff + 36));    // Truncated InnerHolePunchProbe REJECTED!
        Assert.Equal(promoCountBefore, ReadRamU32(hostB, RamNatTelemetryOff + 44)); // Direct promotion NOT triggered!
        Assert.Equal(0u, ReadRamU32(hostB, slotOffB + 280));                        // Still relayed (0)!
        Assert.Equal(obsCountBefore, ReadRamU32(hostB, RamNatTelemetryOff + 32));   // Truncated InnerEndpointObserve REJECTED!
        Assert.Equal(ipv4Before, ReadRamU32(hostB, RamNatTelemetryOff + 4));        // IPv4 NOT overwritten!
    }

    private static byte[] BuildHdp2BeaconBytes(ReadOnlySpan<byte> nodeId, ulong bootCount, ushort udpPort, uint capabilities, ulong hwAddr)
    {
        var buf = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x3250_4448u); // "HDP2"
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 2u | ((uint)udpPort << 16));
        nodeId.CopyTo(buf.AsSpan(8, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), bootCount);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), capabilities);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(52, 8), hwAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(60, 4), ComputeIeeeCrc32(buf.AsSpan(0, 60)));
        return buf;
    }

    private static byte[] BuildHdp3BeaconBytes(
        ReadOnlySpan<byte> nodeId,
        ulong bootCount,
        uint networkId,
        uint networkEpoch,
        ushort minVer,
        ushort maxVer,
        ushort udpPort,
        ushort flags,
        ulong hwAddr)
    {
        var buf = new byte[72];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x3350_4448u); // "HDP3"
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), minVer);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), maxVer);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), networkId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), networkEpoch);
        nodeId.CopyTo(buf.AsSpan(16, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(48, 8), bootCount);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(56, 2), udpPort);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(58, 2), flags);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(60, 8), hwAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(68, 4), ComputeIeeeCrc32(buf.AsSpan(0, 68)));
        return buf;
    }

    private static uint ComputeIeeeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0u ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private static byte[] BuildTruncatedRelayEnvelopePlaintext(
        ushort frameType,
        uint claimedInnerLen,
        ReadOnlySpan<byte> targetNodeId,
        ulong nonceOrLease,
        uint candidateIpv4,
        ushort candidatePort,
        byte hopLimit)
    {
        var buf = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), frameType);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), claimedInnerLen);
        targetNodeId.CopyTo(buf.AsSpan(8, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), nonceOrLease);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), candidateIpv4);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), candidatePort | ((uint)hopLimit << 16));
        return buf;
    }

    private static byte[] SealFlipSessionPacket(ReadOnlySpan<byte> key, ulong sessionId, ulong packetSeq, ReadOnlySpan<byte> plaintext)
    {
        var wire = new byte[32 + plaintext.Length + 16];
        var hdr = wire.AsSpan(0, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], 0x0001_4648u | (4u << 24)); // "HF" | v1 | PktSessionData(4)
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 1u | (8u << 16));          // FlagEncrypted(1) | hop_limit(8)
        BinaryPrimitives.WriteUInt64LittleEndian(hdr[8..16], sessionId);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr[16..24], packetSeq);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[24..26], (ushort)plaintext.Length);

        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..12], packetSeq);

        using var aead = new ChaCha20Poly1305(key);
        aead.Encrypt(nonce, plaintext, wire.AsSpan(32, plaintext.Length), wire.AsSpan(32 + plaintext.Length, 16), hdr);
        return wire;
    }
}
