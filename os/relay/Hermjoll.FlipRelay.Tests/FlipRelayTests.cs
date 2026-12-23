using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Laeradr.Peripherals.Nic;
using Xunit;

namespace Hermjoll.FlipRelay.Tests;

/// <summary>
/// Unit, security-negative-control, and live dual-UDP + HTTP-metrics tests for
/// <see cref="FlipRelayServer"/>, <see cref="FlipRelayOptions"/>, and <see cref="FlipRelayMetrics"/> (R8-13).
/// </summary>
public sealed class FlipRelayTests
{
    private const ulong PeerA = 0x0248_4A00_0002_0001UL;
    private const ulong PeerB = 0x0248_4A00_0002_0002UL;
    private const ulong PeerC = 0x0248_4A00_0002_0003UL;

    private static byte[] MakeOpaqueNicFrame(ulong dstHw, ulong srcHw, string marker)
    {
        var payload = Encoding.UTF8.GetBytes(marker);
        var buf = new byte[NicFrameHeader.ByteSize + payload.Length];
        new NicFrameHeader(dstHw, srcHw, NicProtocolTags.Flip, (ushort)payload.Length, NicFrameAttributes.None).WriteTo(buf);
        payload.CopyTo(buf.AsSpan(NicFrameHeader.ByteSize));
        return buf;
    }

    [Fact]
    public void FlipRelayOptions_ParsesHetznerFlags_Defaults_And_RejectsInvalidArguments()
    {
        var defaults = FlipRelayOptions.Parse([]);
        Assert.Equal(4318, defaults.ListenUdpPort);
        Assert.Equal(0, defaults.AltUdpPort);
        Assert.Equal(1, defaults.HopLimit);
        Assert.Equal(4096, defaults.MaxPeers);
        Assert.Equal(2048, defaults.MaxPeerKbps);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 9108), defaults.MetricsEndPoint);
        Assert.False(defaults.ShowHelp);

        var hetzner = FlipRelayOptions.Parse([
            "--listen-udp", "4318",
            "--alt-udp", "443",
            "--hop-limit", "1",
            "--max-peers", "4096",
            "--max-peer-kbps", "2048",
            "--metrics-bind", "127.0.0.1:9108",
        ]);
        Assert.Equal(4318, hetzner.ListenUdpPort);
        Assert.Equal(443, hetzner.AltUdpPort);
        Assert.Equal(1, hetzner.HopLimit);
        Assert.Equal(4096, hetzner.MaxPeers);
        Assert.Equal(2048, hetzner.MaxPeerKbps);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 9108), hetzner.MetricsEndPoint);

        var noMetrics = FlipRelayOptions.Parse(["--metrics-bind", "none", "--help"]);
        Assert.Null(noMetrics.MetricsEndPoint);
        Assert.True(noMetrics.ShowHelp);

        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--listen-udp", "4318", "--alt-udp", "4318"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--hop-limit", "0"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--hop-limit", "9"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--max-peers", "0"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--max-peer-kbps", "0"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--metrics-bind", "not-an-endpoint"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--unknown-flag"]));
    }

    [Fact]
    public void FlipRelayServer_HasZeroOsNetworkOrUiDependencies()
    {
        var refs = typeof(FlipRelayServer).Assembly.GetReferencedAssemblies()
            .Select(static r => r.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(refs, static n => n.StartsWith("Hermjoll.OS.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(refs, static n => n.StartsWith("Hermjoll.Network.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(refs, static n => n.StartsWith("Verdandi.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(refs, static n => n.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LiveUdp_PrimaryAndAltPort_EndpointObserve_PunchCoordinate_RelayForward_And_HttpMetrics()
    {
        // Bind primary + alt UDP on ephemeral loopback ports + HTTP metrics on ephemeral loopback port!
        var opts = new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            AltUdpPort = 0,
            HopLimit = 1,
            MaxPeers = 16,
            MaxPeerKbps = 2048,
            MetricsEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        };
        // Pick a free alt port cleanly so Options.AltUdpPort > 0 exercises the real secondary UDP listener!
        int altPort;
        using (var probeSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            altPort = ((IPEndPoint)probeSock.Client.LocalEndPoint!).Port;
        }

        opts.AltUdpPort = altPort;

        using var server = new FlipRelayServer(opts);
        server.Start();

        Assert.NotNull(server.LocalPrimaryEndPoint);
        Assert.NotNull(server.LocalAltEndPoint);
        Assert.NotNull(server.LocalMetricsEndPoint);
        Assert.Equal(altPort, server.LocalAltEndPoint!.Port);

        var forwardedFrames = new List<(ulong Src, ulong Dst, byte[] Opaque)>();
        server.FrameForwarded += (_, e) =>
        {
            lock (forwardedFrames)
            {
                forwardedFrames.Add((e.SrcHwAddr, e.DstHwAddr, e.OpaquePayload.ToArray()));
            }
        };

        using var sockA = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sockB = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var epA = (IPEndPoint)sockA.Client.LocalEndPoint!;
        var epB = (IPEndPoint)sockB.Client.LocalEndPoint!;

        // 1. Peer A sends EndpointObserve to PRIMARY UDP socket; Peer B sends EndpointObserve to ALT UDP socket!
        var obsA = UdpRelayProtocol.EncodeEndpointObserve(PeerA, 0xAAAA_0001UL);
        var obsB = UdpRelayProtocol.EncodeEndpointObserve(PeerB, 0xBBBB_0002UL);
        await sockA.SendAsync(obsA, obsA.Length, server.LocalPrimaryEndPoint).ConfigureAwait(true);
        await sockB.SendAsync(obsB, obsB.Length, server.LocalAltEndPoint).ConfigureAwait(true);

        using var rxCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var repARes = await sockA.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        var repBRes = await sockB.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointReport(repARes.Buffer, out var repA));
        Assert.True(UdpRelayProtocol.TryDecodeEndpointReport(repBRes.Buffer, out var repB));
        Assert.Equal(0xAAAA_0001UL, repA.EchoNonce);
        Assert.Equal(epA, repA.ObservedEndPoint);
        Assert.Equal(server.LocalPrimaryEndPoint, repARes.RemoteEndPoint);
        Assert.Equal(0xBBBB_0002UL, repB.EchoNonce);
        Assert.Equal(epB, repB.ObservedEndPoint);
        Assert.Equal(server.LocalAltEndPoint, repBRes.RemoteEndPoint);

        // 2. Peer A requests PunchCoordinate toward Peer B (cross-socket: primary -> alt!)
        var punchReq = UdpRelayProtocol.EncodePunchRequest(PeerA, PeerB, 0x7777_8888_9999_AAAAUL);
        await sockA.SendAsync(punchReq, punchReq.Length, server.LocalPrimaryEndPoint).ConfigureAwait(true);

        var pInstARes = await sockA.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        var pInstBRes = await sockB.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        Assert.True(UdpRelayProtocol.TryDecodePunchInstruction(pInstARes.Buffer, out var instA));
        Assert.True(UdpRelayProtocol.TryDecodePunchInstruction(pInstBRes.Buffer, out var instB));
        Assert.Equal(PeerB, instA.PeerHwAddr);
        Assert.Equal(PeerA, instA.RecipientHwAddr);
        Assert.Equal(epB, instA.PeerEndPoint);
        Assert.Equal(PeerA, instB.PeerHwAddr);
        Assert.Equal(PeerB, instB.RecipientHwAddr);
        Assert.Equal(epA, instB.PeerEndPoint);
        Assert.Equal(instA.PunchNonce, instB.PunchNonce);

        // 3. Peer A sends opaque RelayForward(hop_limit=1) -> Peer B receives verbatim payload with hop_limit decremented to 0!
        var opaque = MakeOpaqueNicFrame(PeerB, PeerA, "OPAQUE-PQ-CIPHERTEXT-BYTES");
        var fwd = UdpRelayProtocol.EncodeRelayForward(hopLimit: 1, PeerA, PeerB, opaque);
        await sockA.SendAsync(fwd, fwd.Length, server.LocalPrimaryEndPoint).ConfigureAwait(true);

        var fwdRx = await sockB.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        Assert.True(UdpRelayProtocol.TryDecodeRelayForward(fwdRx.Buffer, out var fwdEnv));
        Assert.Equal((byte)0, fwdEnv.HopLimit); // Decremented 1 -> 0!
        Assert.Equal(PeerA, fwdEnv.SrcHwAddr);
        Assert.Equal(PeerB, fwdEnv.DstHwAddr);
        Assert.Equal(opaque, fwdEnv.OpaquePayload.ToArray());

        // 4. Broadcast discovery RelayForward(dst=BroadcastAddress) from Peer A reaches Peer B (not echoed back to Peer A)!
        var bcastOpaque = MakeOpaqueNicFrame(NicConstants.BroadcastAddress, PeerA, "HDP2-DISCOVERY");
        var bcastFwd = UdpRelayProtocol.EncodeRelayForward(hopLimit: 5, PeerA, NicConstants.BroadcastAddress, bcastOpaque);
        await sockA.SendAsync(bcastFwd, bcastFwd.Length, server.LocalPrimaryEndPoint).ConfigureAwait(true);

        var bcastRx = await sockB.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        Assert.True(UdpRelayProtocol.TryDecodeRelayForward(bcastRx.Buffer, out var bcastEnv));
        Assert.Equal((byte)0, bcastEnv.HopLimit); // Clamped to server --hop-limit 1 then decremented to 0!
        Assert.Equal(bcastOpaque, bcastEnv.OpaquePayload.ToArray());

        // 5. Negative control: RelayForward with hop_limit == 0 MUST be dropped immediately (never reaches Peer B)!
        var zeroHop = UdpRelayProtocol.EncodeRelayForward(hopLimit: 0, PeerA, PeerB, opaque);
        await sockA.SendAsync(zeroHop, zeroHop.Length, server.LocalPrimaryEndPoint).ConfigureAwait(true);
        Assert.True(SpinWait.SpinUntil(() => server.GetMetricsSnapshot().HopLimitZeroDropped >= 1, TimeSpan.FromSeconds(5)));

        // 6. Query live loopback HTTP /metrics & /healthz endpoints!
        var metricsResp = await HttpGetRawAsync(server.LocalMetricsEndPoint!, "/metrics").ConfigureAwait(true);
        Assert.Contains("HTTP/1.1 200 OK", metricsResp, StringComparison.Ordinal);
        Assert.Contains("hermjoll_relay_active_peers 2", metricsResp, StringComparison.Ordinal);
        Assert.Contains("hermjoll_relay_endpoint_observes_total 2", metricsResp, StringComparison.Ordinal);
        Assert.Contains("hermjoll_relay_punch_coordinates_total 1", metricsResp, StringComparison.Ordinal);
        Assert.Contains("hermjoll_relay_forwards_total 1", metricsResp, StringComparison.Ordinal);
        Assert.Contains("hermjoll_relay_broadcasts_total 1", metricsResp, StringComparison.Ordinal);
        Assert.Contains("hermjoll_relay_hop_limit_zero_dropped_total 1", metricsResp, StringComparison.Ordinal);

        var healthResp = await HttpGetRawAsync(server.LocalMetricsEndPoint!, "/healthz").ConfigureAwait(true);
        Assert.Contains("HTTP/1.1 200 OK", healthResp, StringComparison.Ordinal);
        Assert.Contains("ok", healthResp, StringComparison.Ordinal);

        var notFoundResp = await HttpGetRawAsync(server.LocalMetricsEndPoint!, "/missing").ConfigureAwait(true);
        Assert.Contains("HTTP/1.1 404 Not Found", notFoundResp, StringComparison.Ordinal);

        lock (forwardedFrames)
        {
            Assert.Equal(2, forwardedFrames.Count);
        }
    }

    [Fact]
    public void SecurityNegativeControls_HopLimitZero_SelfLoop_MaxPeersAndEviction_RateLimit_And_MalformedOversized()
    {
        var opts = new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            HopLimit = 1,
            MaxPeers = 2,
            MaxPeerKbps = 8, // 1000 B/s, burst 2048 B -> trips immediately on sustained flood!
            PeerTtlSeconds = 10,
            MetricsEndPoint = null,
        };
        using var server = new FlipRelayServer(opts);

        var sent = new List<(byte[] Bytes, IPEndPoint Target, int Slot)>();
        void Sink(byte[] b, IPEndPoint ep, int slot) => sent.Add((b, ep, slot));

        var epA = new IPEndPoint(IPAddress.Parse("198.51.100.1"), 40001);
        var epB = new IPEndPoint(IPAddress.Parse("198.51.100.2"), 40002);
        var epC = new IPEndPoint(IPAddress.Parse("198.51.100.3"), 40003);
        var t0 = Stopwatch.GetTimestamp();

        // 1. Register PeerA and PeerB (fills MaxPeers = 2).
        server.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerA), epA, 0, Sink, t0);
        server.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerB), epB, 0, Sink, t0);
        Assert.Equal(2, server.ActivePeerCount);

        // 2. PeerC rejected while table full & peers fresh (PeerCapDropped == 1)!
        server.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerC), epC, 0, Sink, t0);
        Assert.Equal(2, server.ActivePeerCount);
        Assert.Equal(1, server.GetMetricsSnapshot().PeerCapDropped);

        // 3. hop_limit == 0 MUST drop immediately (0 sent, HopLimitZeroDropped == 1)!
        sent.Clear();
        var opaque1000 = new byte[1000];
        new NicFrameHeader(PeerB, PeerA, NicProtocolTags.Flip, (ushort)(1000 - NicFrameHeader.ByteSize), NicFrameAttributes.None).WriteTo(opaque1000);
        var zeroHop = UdpRelayProtocol.EncodeRelayForward(0, PeerA, PeerB, opaque1000);
        server.ProcessDatagram(zeroHop, epA, 0, Sink, t0);
        Assert.Empty(sent);
        Assert.Equal(1, server.GetMetricsSnapshot().HopLimitZeroDropped);

        // 4. Self-loop RelayForward (dst == src) MUST drop immediately!
        var selfLoop = UdpRelayProtocol.EncodeRelayForward(1, PeerA, PeerA, opaque1000);
        server.ProcessDatagram(selfLoop, epA, 0, Sink, t0);
        Assert.Empty(sent);
        Assert.Equal(1, server.GetMetricsSnapshot().SelfLoopDropped);

        // 5. Malformed & oversized datagrams MUST drop cleanly!
        server.ProcessDatagram(Encoding.ASCII.GetBytes("NOT-HRLY-GARBAGE"), epA, 0, Sink, t0);
        server.ProcessDatagram(new byte[FlipRelayProtocol.MaxDatagramBytes + 1], epA, 0, Sink, t0);
        Assert.Equal(1, server.GetMetricsSnapshot().MalformedDropped);
        Assert.Equal(1, server.GetMetricsSnapshot().OversizedDropped);

        // 6. Per-peer token-bucket rate limiter: burst = 2048 B -> 1st frame (~1028 B) succeeds, 2nd fails or 3rd fails!
        sent.Clear();
        var validFwd = UdpRelayProtocol.EncodeRelayForward(1, PeerA, PeerB, opaque1000);
        for (var i = 0; i < 6; i++)
        {
            server.ProcessDatagram(validFwd, epA, 0, Sink, t0);
        }

        Assert.InRange(sent.Count, 1, 2);
        Assert.True(server.GetMetricsSnapshot().RateLimitedDropped >= 4);

        // 7. After advancing time beyond PeerTtlSeconds (10 s), stale peers evict so PeerC registers cleanly!
        var tExpired = t0 + (long)(15.0 * Stopwatch.Frequency);
        server.ProcessDatagram(UdpRelayProtocol.EncodeEndpointObserve(PeerC, 42UL), epC, 0, Sink, tExpired);
        Assert.Equal(1, server.ActivePeerCount);
        Assert.Equal(1, server.GetMetricsSnapshot().EndpointObservesHandled);
    }

    [Fact]
    public void SecurityAudit_Defect3_AntiHijack_EndpointMismatchDropped_PreservesBucketAndPunch_And_AllowsRebindAfterTtl()
    {
        var opts = new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            HopLimit = 1,
            MaxPeers = 16,
            MaxPeerKbps = 8, // 1000 B/s, 2048 B burst -> proves attacker cannot drain VictimA's bucket!
            PeerTtlSeconds = 10,
            MetricsEndPoint = null,
        };
        using var server = new FlipRelayServer(opts);

        var sent = new List<(byte[] Bytes, IPEndPoint Target, int Slot)>();
        void Sink(byte[] b, IPEndPoint ep, int slot) => sent.Add((b, ep, slot));

        var epA = new IPEndPoint(IPAddress.Parse("198.51.100.10"), 41001);
        var epANew = new IPEndPoint(IPAddress.Parse("198.51.100.11"), 41099);
        var epB = new IPEndPoint(IPAddress.Parse("198.51.100.20"), 41002);
        var epEvil = new IPEndPoint(IPAddress.Parse("203.0.113.66"), 6666);
        var t0 = Stopwatch.GetTimestamp();

        // Register legitimate VictimA and VictimB.
        server.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerA), epA, 0, Sink, t0);
        server.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerB), epB, 0, Sink, t0);
        Assert.Equal(2, server.ActivePeerCount);

        // Attacker at epEvil tries to hijack PeerA, starve its bucket, and poison PunchCoordinate while fresh!
        var t1 = t0 + (long)(1.0 * Stopwatch.Frequency);
        var spoofOpaque = MakeOpaqueNicFrame(PeerB, PeerA, "SPOOFED-FLOOD-PAYLOAD");
        var spoofFwd = UdpRelayProtocol.EncodeRelayForward(1, PeerA, PeerB, spoofOpaque);
        sent.Clear();
        server.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerA), epEvil, 0, Sink, t1);
        server.ProcessDatagram(UdpRelayProtocol.EncodeEndpointObserve(PeerA, 0xBAD1UL), epEvil, 0, Sink, t1);
        server.ProcessDatagram(UdpRelayProtocol.EncodePunchRequest(PeerA, PeerB, 0xBAD2UL), epEvil, 0, Sink, t1);
        for (var i = 0; i < 10; i++)
        {
            server.ProcessDatagram(spoofFwd, epEvil, 0, Sink, t1);
        }

        Assert.Empty(sent);
        var snapAfterAttack = server.GetMetricsSnapshot();
        Assert.Equal(13, snapAfterAttack.EndpointMismatchDropped);
        Assert.Equal(0, snapAfterAttack.RateLimitedDropped);

        // VictimA's bucket MUST NOT have been drained by epEvil: VictimA can still send a 1000B RelayForward!
        var legitOpaque = new byte[1000];
        new NicFrameHeader(PeerB, PeerA, NicProtocolTags.Flip, (ushort)(1000 - NicFrameHeader.ByteSize), NicFrameAttributes.None).WriteTo(legitOpaque);
        server.ProcessDatagram(UdpRelayProtocol.EncodeRelayForward(1, PeerA, PeerB, legitOpaque), epA, 0, Sink, t1);
        Assert.Single(sent);
        Assert.Equal(epB, sent[0].Target);

        // VictimB requesting PunchCoordinate toward PeerA MUST receive real epA (NEVER epEvil)!
        sent.Clear();
        server.ProcessDatagram(UdpRelayProtocol.EncodePunchRequest(PeerB, PeerA, 0xCAFE_0001UL), epB, 0, Sink, t1);
        Assert.Equal(2, sent.Count);
        Assert.True(UdpRelayProtocol.TryDecodePunchInstruction(sent[0].Bytes, out var instToB));
        Assert.True(UdpRelayProtocol.TryDecodePunchInstruction(sent[1].Bytes, out var instToA));
        Assert.Equal(epB, sent[0].Target);
        Assert.Equal(epA, instToB.PeerEndPoint); // Real VictimA endpoint, NOT epEvil!
        Assert.Equal(epA, sent[1].Target);
        Assert.Equal(epB, instToA.PeerEndPoint);

        // EvictStalePeers while fresh MUST NOT evict or alter ActivePeerCount.
        Assert.Equal(0, server.EvictStalePeers(t1));
        Assert.Equal(2, server.ActivePeerCount);

        // After PeerTtlSeconds expires, PeerA can legitimately re-bind from epANew!
        var tExpired = t1 + (long)(12.0 * Stopwatch.Frequency);
        sent.Clear();
        server.ProcessDatagram(UdpRelayProtocol.EncodeEndpointObserve(PeerA, 0x9999UL), epANew, 0, Sink, tExpired);
        Assert.Single(sent);
        Assert.Equal(epANew, sent[0].Target);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointReport(sent[0].Bytes, out var reboundRep));
        Assert.Equal(epANew, reboundRep.ObservedEndPoint);
        Assert.Equal(13, server.GetMetricsSnapshot().EndpointMismatchDropped); // No new mismatch!

        // Re-touch PeerB and verify PunchCoordinate toward PeerA now reports epANew!
        server.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerB), epB, 0, Sink, tExpired);
        sent.Clear();
        server.ProcessDatagram(UdpRelayProtocol.EncodePunchRequest(PeerB, PeerA, 0xCAFE_0002UL), epB, 0, Sink, tExpired);
        Assert.Equal(2, sent.Count);
        Assert.True(UdpRelayProtocol.TryDecodePunchInstruction(sent[0].Bytes, out var instNewToB));
        Assert.Equal(epANew, instNewToB.PeerEndPoint);
        Assert.Equal(epANew, sent[1].Target);
    }

    [Fact]
    public void SecurityAudit_Defect4_ControlRateLimits_MulticastRejection_And_BroadcastMtuAndFanoutCaps()
    {
        var opts = new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            HopLimit = 1,
            MaxPeers = 64,
            MaxPeerKbps = 8, // 2048 B burst -> EndpointObserve (40 B) allows 51 responses, drops the rest!
            PeerTtlSeconds = 120,
            MetricsEndPoint = null,
        };
        using var server = new FlipRelayServer(opts);

        var sent = new List<(byte[] Bytes, IPEndPoint Target, int Slot)>();
        void Sink(byte[] b, IPEndPoint ep, int slot) => sent.Add((b, ep, slot));
        var t0 = Stopwatch.GetTimestamp();

        // 1. Non-broadcast multicast DstHwAddr MUST be rejected BEFORE peer registration!
        var multicastDst = NicConstants.MulticastBitMask | 0x0042UL;
        var mcastOpaque = MakeOpaqueNicFrame(multicastDst, PeerA, "MCAST-DISALLOWED");
        var epA = new IPEndPoint(IPAddress.Parse("198.51.100.30"), 42001);
        server.ProcessDatagram(UdpRelayProtocol.EncodeRelayForward(1, PeerA, multicastDst, mcastOpaque), epA, 0, Sink, t0);
        Assert.Empty(sent);
        Assert.Equal(0, server.ActivePeerCount); // Rejected BEFORE registering PeerA!
        Assert.Equal(1, server.GetMetricsSnapshot().MalformedDropped);

        // 2. Oversized broadcast payload (> 1200 B WAN discovery MTU) MUST be rejected as malformed!
        var epB = new IPEndPoint(IPAddress.Parse("198.51.100.31"), 42002);
        server.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerB), epB, 0, Sink, t0);
        var tooBigBroadcast = new byte[FlipRelayServer.MaxBroadcastOpaquePayloadBytes + 1];
        new NicFrameHeader(NicConstants.BroadcastAddress, PeerA, NicProtocolTags.LinkDiscovery, (ushort)(tooBigBroadcast.Length - NicFrameHeader.ByteSize), NicFrameAttributes.None).WriteTo(tooBigBroadcast);
        server.ProcessDatagram(UdpRelayProtocol.EncodeRelayForward(1, PeerA, NicConstants.BroadcastAddress, tooBigBroadcast), epA, 0, Sink, t0);
        Assert.Empty(sent);
        Assert.Equal(1, server.ActivePeerCount); // Only PeerB registered; oversized broadcast dropped before registering PeerA!
        Assert.Equal(2, server.GetMetricsSnapshot().MalformedDropped);

        // 3. Valid <= 1200 B broadcast payload succeeds!
        var maxOkBroadcast = new byte[FlipRelayServer.MaxBroadcastOpaquePayloadBytes];
        new NicFrameHeader(NicConstants.BroadcastAddress, PeerA, NicProtocolTags.LinkDiscovery, (ushort)(maxOkBroadcast.Length - NicFrameHeader.ByteSize), NicFrameAttributes.None).WriteTo(maxOkBroadcast);
        server.ProcessDatagram(UdpRelayProtocol.EncodeRelayForward(1, PeerA, NicConstants.BroadcastAddress, maxOkBroadcast), epA, 0, Sink, t0);
        Assert.Single(sent);
        Assert.Equal(epB, sent[0].Target);

        // 4. EndpointObserve rate limiting: flood 80 probes from PeerC at t0 -> trips RateLimitedDropped!
        var epC = new IPEndPoint(IPAddress.Parse("198.51.100.32"), 42003);
        sent.Clear();
        for (var i = 0; i < 80; i++)
        {
            server.ProcessDatagram(UdpRelayProtocol.EncodeEndpointObserve(PeerC, (ulong)(i + 1)), epC, 0, Sink, t0);
        }

        var expectedAllowed = 2048 / UdpRelayProtocol.EndpointReportSize; // floor(2048 / 48) == 42
        Assert.Equal(expectedAllowed, sent.Count);
        Assert.Equal(80 - expectedAllowed, server.GetMetricsSnapshot().RateLimitedDropped);

        // 5. Broadcast fanout strictly capped at FlipRelayServer.MaxBroadcastFanout (16) even with 24 active peers!
        using var fanoutServer = new FlipRelayServer(new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            MaxPeers = 64,
            MaxPeerKbps = 2048,
            MetricsEndPoint = null,
        });
        var fanoutSent = new List<(byte[] Bytes, IPEndPoint Target, int Slot)>();
        void FanoutSink(byte[] b, IPEndPoint ep, int slot) => fanoutSent.Add((b, ep, slot));
        for (var i = 0; i < 24; i++)
        {
            var hw = 0x0248_4A00_0099_0001UL + (ulong)i;
            fanoutServer.ProcessDatagram(
                UdpRelayProtocol.EncodeKeepalive(hw),
                new IPEndPoint(IPAddress.Parse("198.51.100.50"), 45000 + i),
                0,
                FanoutSink,
                t0);
        }

        var smallBcast = MakeOpaqueNicFrame(NicConstants.BroadcastAddress, PeerA, "HDP2-FANOUT-CHECK");
        fanoutServer.ProcessDatagram(
            UdpRelayProtocol.EncodeRelayForward(1, PeerA, NicConstants.BroadcastAddress, smallBcast),
            epA,
            0,
            FanoutSink,
            t0);
        Assert.Equal(FlipRelayServer.MaxBroadcastFanout, fanoutSent.Count);
        Assert.Equal(16, FlipRelayServer.MaxBroadcastFanout);
    }

    [Fact]
    public async Task SecurityAudit_Defect5_MetricsLoopbackOnly_SlowlorisTimeout_FragmentedRequest_And_ExactTargets()
    {
        // 1. Non-loopback --metrics-bind MUST be rejected by BOTH Parse and Validate (including IPv4-mapped IPv6)!
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--metrics-bind", "0.0.0.0:9108"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--metrics-bind", "[::]:9108"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--metrics-bind", "192.168.1.50:9108"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--metrics-bind", "[::ffff:192.168.1.50]:9108"]));
        Assert.Throws<ArgumentException>(() => new FlipRelayOptions { MetricsEndPoint = new IPEndPoint(IPAddress.Any, 9108) }.Validate());
        Assert.Throws<ArgumentException>(() => new FlipRelayOptions { MetricsEndPoint = new IPEndPoint(IPAddress.Parse("::ffff:10.0.0.1"), 9108) }.Validate());

        // Loopback IPv6 & IPv4-mapped loopback are accepted.
        var v6Loopback = FlipRelayOptions.Parse(["--metrics-bind", "[::1]:9108"]);
        Assert.Equal(IPAddress.IPv6Loopback, v6Loopback.MetricsEndPoint!.Address);
        var mappedLoopback = FlipRelayOptions.Parse(["--metrics-bind", "[::ffff:127.0.0.1]:9108"]);
        Assert.NotNull(mappedLoopback.MetricsEndPoint);

        using var server = new FlipRelayServer(new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            MetricsEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        });
        server.Start();
        var metricsEp = server.LocalMetricsEndPoint!;

        // 2. Exact target matching: /metrics-anything -> 404 Not Found, /metrics -> 200 OK (with endpoint_mismatch metric)!
        var badTargetResp = await HttpGetRawAsync(metricsEp, "/metrics-anything").ConfigureAwait(true);
        Assert.Contains("HTTP/1.1 404 Not Found", badTargetResp, StringComparison.Ordinal);

        var badHealthResp = await HttpGetRawAsync(metricsEp, "/healthz-extra").ConfigureAwait(true);
        Assert.Contains("HTTP/1.1 404 Not Found", badHealthResp, StringComparison.Ordinal);

        // 3. Fragmented TCP request line ("GET /met" then "rics HTTP/1.1\r\n\r\n") MUST succeed cleanly!
        using (var fragTcp = new TcpClient())
        {
            await fragTcp.ConnectAsync(metricsEp.Address, metricsEp.Port).ConfigureAwait(true);
            using var fragStream = fragTcp.GetStream();
            await fragStream.WriteAsync(Encoding.ASCII.GetBytes("GET /met")).ConfigureAwait(true);
            await fragStream.FlushAsync().ConfigureAwait(true);
            await Task.Delay(25).ConfigureAwait(true);
            await fragStream.WriteAsync(Encoding.ASCII.GetBytes("rics HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n")).ConfigureAwait(true);
            await fragStream.FlushAsync().ConfigureAwait(true);
            using var ms = new MemoryStream();
            await fragStream.CopyToAsync(ms).ConfigureAwait(true);
            var fragResp = Encoding.UTF8.GetString(ms.ToArray());
            Assert.Contains("HTTP/1.1 200 OK", fragResp, StringComparison.Ordinal);
            Assert.Contains("hermjoll_relay_endpoint_mismatch_dropped_total 0", fragResp, StringComparison.Ordinal);
        }

        // 4. Slowloris silent client connects and sends nothing -> server MUST cleanly close within ~2.5-3.5 s!
        using var slowTcp = new TcpClient();
        await slowTcp.ConnectAsync(metricsEp.Address, metricsEp.Port).ConfigureAwait(true);
        using var slowStream = slowTcp.GetStream();
        var sw = Stopwatch.StartNew();
        using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var probeBuf = new byte[16];
        var bytesRead = await slowStream.ReadAsync(probeBuf, waitCts.Token).ConfigureAwait(true);
        sw.Stop();
        Assert.Equal(0, bytesRead); // Clean server-initiated EOF!
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.5, 3.8);
    }

    [Fact]
    public async Task R906_EpochAndNetworkIsolation_DropsStalePeersWithZeroForwardedBytes_EmitsAntiAmplificationAdvisory_And_RelaysMatchingEpoch()
    {
        // 1. CLI parsing for --network-id and --network-epoch (default HMJ1 / Epoch 1; epoch 0 & net_id 0 rejected!).
        var defaults = FlipRelayOptions.Parse([]);
        Assert.Equal(UdpRelayProtocol.DefaultNetworkId, defaults.NetworkId);
        Assert.Equal(1u, defaults.NetworkEpoch);

        var epoch2Opts = FlipRelayOptions.Parse(["--network-id", "HMJ1", "--network-epoch", "2"]);
        Assert.Equal(0x484D_4A31u, epoch2Opts.NetworkId);
        Assert.Equal(2u, epoch2Opts.NetworkEpoch);

        var testnetOpts = FlipRelayOptions.Parse(["--network-id", "HMJT", "--network-epoch", "7"]);
        Assert.Equal(0x484D_4A54u, testnetOpts.NetworkId);
        Assert.Equal(7u, testnetOpts.NetworkEpoch);

        var localHexOpts = FlipRelayOptions.Parse(["--network-id", "0x484D4A4C", "--network-epoch", "3"]);
        Assert.Equal(0x484D_4A4Cu, localHexOpts.NetworkId);
        Assert.Equal(3u, localHexOpts.NetworkEpoch);

        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--network-epoch", "0"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--network-epoch", "-1"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--network-id", "0x0"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--network-id", "BADID"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FlipRelayOptions { NetworkEpoch = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new FlipRelayOptions { NetworkId = 0 }.Validate());

        // 2. Deterministic enforcement on Epoch 2 relay: Epoch 1 & Testnet peers get ZERO forwarded bytes + rate-limited 20B advisory!
        using var detServer = new FlipRelayServer(new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            NetworkId = UdpRelayProtocol.DefaultNetworkId,
            NetworkEpoch = 2u,
            HasSunsetNotice = true,
            MetricsEndPoint = null,
        });

        var sent = new List<(byte[] Bytes, IPEndPoint Target, int Slot)>();
        void Sink(byte[] b, IPEndPoint ep, int slot) => sent.Add((b, ep, slot));

        var epEpoch2A = new IPEndPoint(IPAddress.Parse("198.51.100.101"), 50001);
        var epEpoch2B = new IPEndPoint(IPAddress.Parse("198.51.100.102"), 50002);
        var epEpoch1 = new IPEndPoint(IPAddress.Parse("198.51.100.103"), 50003);
        var epTestnet = new IPEndPoint(IPAddress.Parse("198.51.100.104"), 50004);
        var t0 = Stopwatch.GetTimestamp();

        // Register legitimate Epoch 2 peers A & B.
        detServer.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerA, UdpRelayProtocol.DefaultNetworkId, 2u), epEpoch2A, 0, Sink, t0);
        detServer.ProcessDatagram(UdpRelayProtocol.EncodeKeepalive(PeerB, UdpRelayProtocol.DefaultNetworkId, 2u), epEpoch2B, 0, Sink, t0);
        Assert.Equal(2, detServer.ActivePeerCount);
        Assert.Empty(sent);

        // Stale Epoch 1 peer sends Keepalive, EndpointObserve, PunchCoordinate, and RelayForward (unicast & broadcast)!
        var staleOpaque = MakeOpaqueNicFrame(PeerB, PeerC, "STALE-EPOCH-1-PAYLOAD");
        var staleKa = UdpRelayProtocol.EncodeKeepalive(PeerC, UdpRelayProtocol.DefaultNetworkId, 1u);
        var staleObs = UdpRelayProtocol.EncodeEndpointObserve(PeerC, 0x1111UL, UdpRelayProtocol.DefaultNetworkId, 1u);
        var stalePunch = UdpRelayProtocol.EncodePunchRequest(PeerC, PeerB, 0x2222UL, UdpRelayProtocol.DefaultNetworkId, 1u);
        var staleFwd = UdpRelayProtocol.EncodeRelayForward(1, PeerC, PeerB, staleOpaque, UdpRelayProtocol.DefaultNetworkId, 1u);
        var staleBcast = UdpRelayProtocol.EncodeRelayForward(1, PeerC, NicConstants.BroadcastAddress, staleOpaque, UdpRelayProtocol.DefaultNetworkId, 1u);

        detServer.ProcessDatagram(staleKa, epEpoch1, 0, Sink, t0);
        detServer.ProcessDatagram(staleObs, epEpoch1, 0, Sink, t0);
        detServer.ProcessDatagram(stalePunch, epEpoch1, 0, Sink, t0);
        detServer.ProcessDatagram(staleFwd, epEpoch1, 0, Sink, t0);
        detServer.ProcessDatagram(staleBcast, epEpoch1, 0, Sink, t0);

        // ZERO cross-epoch bytes forwarded to PeerA or PeerB; PeerC NEVER registered; strictly 1 rate-limited 20B advisory!
        Assert.Equal(2, detServer.ActivePeerCount);
        Assert.Single(sent);
        Assert.Equal(epEpoch1, sent[0].Target);
        Assert.Equal(UdpRelayProtocol.EpochMismatchAdvisorySize, sent[0].Bytes.Length);
        Assert.True(sent[0].Bytes.Length < staleKa.Length, "EpochMismatchAdvisory must be strictly smaller than smallest inbound request (< 1x anti-amplification).");
        Assert.True(FlipRelayProtocol.TryDecodeEpochMismatchAdvisory(sent[0].Bytes, out var epAdv));
        Assert.Equal(UdpRelayProtocol.DefaultNetworkId, epAdv.RelayNetworkId);
        Assert.Equal(2u, epAdv.RelayNetworkEpoch);
        Assert.Equal(UdpRelayProtocol.ReasonNetworkEpochMismatch, epAdv.ReasonCode);
        Assert.Equal(UdpRelayProtocol.AdvisoryFlagHasSunsetNotice, epAdv.Flags);

        // After advisory cooldown elapses (t0 + 2s), a Testnet (HMJT) peer receives ReasonNetworkIdMismatch (0x8541).
        var tLater = t0 + (long)(2.0 * Stopwatch.Frequency);
        sent.Clear();
        detServer.ProcessDatagram(UdpRelayProtocol.EncodeEndpointObserve(PeerC, 0x3333UL, UdpRelayProtocol.TestnetNetworkId, 2u), epTestnet, 0, Sink, tLater);
        Assert.Single(sent);
        Assert.True(FlipRelayProtocol.TryDecodeEpochMismatchAdvisory(sent[0].Bytes, out var netAdv));
        Assert.Equal(UdpRelayProtocol.ReasonNetworkIdMismatch, netAdv.ReasonCode);

        var detSnap = detServer.GetMetricsSnapshot();
        Assert.Equal(6L, detSnap.EpochMismatchDropped);
        Assert.Equal(2L, detSnap.EpochAdvisoriesSent);
        Assert.Equal(0L, detSnap.RelayedBytesForwarded);

        // 3. Live UDP + HTTP /metrics integration with Epoch 2 relay: Epoch 2 peers relay cleanly, Epoch 1 receives advisory!
        using var liveRelay = new FlipRelayServer(new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            NetworkId = UdpRelayProtocol.DefaultNetworkId,
            NetworkEpoch = 2u,
            MetricsEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        });
        liveRelay.Start();

        using var sockEpoch2A = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sockEpoch2B = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sockEpoch1 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var rxCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Epoch 2 peers observe and relay cleanly.
        var obs2A = UdpRelayProtocol.EncodeEndpointObserve(PeerA, 0xE201UL, UdpRelayProtocol.DefaultNetworkId, 2u);
        var obs2B = UdpRelayProtocol.EncodeEndpointObserve(PeerB, 0xE202UL, UdpRelayProtocol.DefaultNetworkId, 2u);
        await sockEpoch2A.SendAsync(obs2A, obs2A.Length, liveRelay.LocalPrimaryEndPoint!).ConfigureAwait(true);
        await sockEpoch2B.SendAsync(obs2B, obs2B.Length, liveRelay.LocalPrimaryEndPoint!).ConfigureAwait(true);

        var rep2A = await sockEpoch2A.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        var rep2B = await sockEpoch2B.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointReport(rep2A.Buffer, out var decRep2A));
        Assert.True(UdpRelayProtocol.TryDecodeEndpointReport(rep2B.Buffer, out var decRep2B));
        Assert.Equal(2u, decRep2A.NetworkEpoch);
        Assert.Equal(2u, decRep2B.NetworkEpoch);

        // Epoch 1 peer sends RelayForward -> gets 20B EpochMismatchAdvisory, ZERO bytes delivered to sockEpoch2B!
        var e1Fwd = UdpRelayProtocol.EncodeRelayForward(1, PeerC, PeerB, staleOpaque, UdpRelayProtocol.DefaultNetworkId, 1u);
        await sockEpoch1.SendAsync(e1Fwd, e1Fwd.Length, liveRelay.LocalPrimaryEndPoint!).ConfigureAwait(true);
        var e1Rx = await sockEpoch1.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        Assert.True(UdpRelayProtocol.TryDecodeEpochMismatchAdvisory(e1Rx.Buffer, out var liveAdv));
        Assert.Equal(2u, liveAdv.RelayNetworkEpoch);
        Assert.Equal(UdpRelayProtocol.ReasonNetworkEpochMismatch, liveAdv.ReasonCode);

        // Epoch 2 PeerA forwards to Epoch 2 PeerB -> succeeds cleanly!
        var e2Opaque = MakeOpaqueNicFrame(PeerB, PeerA, "EPOCH-2-VERIFIED-PAYLOAD");
        var e2Fwd = UdpRelayProtocol.EncodeRelayForward(1, PeerA, PeerB, e2Opaque, UdpRelayProtocol.DefaultNetworkId, 2u);
        await sockEpoch2A.SendAsync(e2Fwd, e2Fwd.Length, liveRelay.LocalPrimaryEndPoint!).ConfigureAwait(true);
        var e2Rx = await sockEpoch2B.ReceiveAsync(rxCts.Token).ConfigureAwait(true);
        Assert.True(UdpRelayProtocol.TryDecodeRelayForward(e2Rx.Buffer, out var decE2Fwd));
        Assert.Equal(2u, decE2Fwd.NetworkEpoch);
        Assert.Equal(e2Opaque, decE2Fwd.OpaquePayload.ToArray());

        var metricsText = await HttpGetRawAsync(liveRelay.LocalMetricsEndPoint!, "/metrics").ConfigureAwait(true);
        Assert.Contains("hermjoll_relay_epoch_mismatch_dropped_total 1", metricsText, StringComparison.Ordinal);
        Assert.Contains("hermjoll_relay_epoch_advisories_sent_total 1", metricsText, StringComparison.Ordinal);
    }

    [Fact]
    public void R906_SecurityAudit_Pass1_SpoofedSourceSaturation_NonEvictingRateLimiter_And_StrictCliParsing()
    {
        // Finding 8: Strict CLI parsing rejects whitespace-padded hex ("0x 1234"), empty hex ("0x"), and signed integers ("+2", "+1")!
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--network-id", "0x 1234"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--network-id", "0x"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--network-id", "+1"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--network-epoch", "+2"]));
        Assert.Throws<ArgumentException>(() => FlipRelayOptions.Parse(["--network-epoch", " 2 3"]));

        // Finding 2: > MaxAdvisoryRateLimitEntries (4096) spoofed ports within cooldown MUST fail closed in O(1),
        // NEVER evict unexpired entries, keep source #0 suppressed, and recover cleanly after cooldown elapses!
        using var server = new FlipRelayServer(new FlipRelayOptions
        {
            BindAddress = IPAddress.Loopback,
            ListenUdpPort = 0,
            NetworkId = UdpRelayProtocol.DefaultNetworkId,
            NetworkEpoch = 2u,
            MetricsEndPoint = null,
        });

        var sentCount = 0;
        void Sink(byte[] _, IPEndPoint __, int ___) => sentCount++;

        var staleKa = UdpRelayProtocol.EncodeKeepalive(PeerC, UdpRelayProtocol.DefaultNetworkId, 1u);
        var t0 = Stopwatch.GetTimestamp();
        const int cap = FlipRelayServer.MaxAdvisoryRateLimitEntries;

        // Fill all 4096 advisory slots with distinct spoofed source ports at t0.
        for (var i = 0; i < cap; i++)
        {
            var ep = new IPEndPoint(IPAddress.Parse("198.51.100.200"), 10_000 + i);
            server.ProcessDatagram(staleKa, ep, 0, Sink, t0);
        }

        Assert.Equal(cap, sentCount);

        // Send 500 MORE spoofed sources while table is full and unexpired -> MUST fail closed (0 advisories emitted)!
        for (var i = 0; i < 500; i++)
        {
            var ep = new IPEndPoint(IPAddress.Parse("198.51.100.201"), 10_000 + i);
            server.ProcessDatagram(staleKa, ep, 0, Sink, t0);
        }

        Assert.Equal(cap, sentCount);

        // Replaying original source #0 within cooldown MUST STILL be suppressed (proving zero eviction of active entries)!
        var ep0 = new IPEndPoint(IPAddress.Parse("198.51.100.200"), 10_000);
        server.ProcessDatagram(staleKa, ep0, 0, Sink, t0);
        Assert.Equal(cap, sentCount);

        var snapBeforeExpiry = server.GetMetricsSnapshot();
        Assert.Equal(cap + 501, snapBeforeExpiry.EpochMismatchDropped);
        Assert.Equal(cap, snapBeforeExpiry.EpochAdvisoriesSent);

        // After cooldown elapses, expired entries prune cleanly and a new spoofed/legit endpoint receives an advisory!
        var tAfterCooldown = t0 + (long)(2.0 * Stopwatch.Frequency);
        var epFresh = new IPEndPoint(IPAddress.Parse("198.51.100.202"), 20_000);
        server.ProcessDatagram(staleKa, epFresh, 0, Sink, tAfterCooldown);
        Assert.Equal(cap + 1, sentCount);
    }

    private static async Task<string> HttpGetRawAsync(IPEndPoint ep, string path)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(ep.Address, ep.Port).ConfigureAwait(false);
        using var stream = tcp.GetStream();
        var req = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms).ConfigureAwait(false);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
