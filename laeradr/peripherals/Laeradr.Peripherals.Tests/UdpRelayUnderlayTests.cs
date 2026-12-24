using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Peripherals.Tests;

/// <summary>
/// Unit &amp; loopback tests for <see cref="UdpRelayProtocol"/> and <see cref="UdpEncapBackend"/>
/// WAN NAT-traversal / relay underlay (R8-13, SPEC-NETWORK-IP-PROTOCOL Section 7).
/// </summary>
public sealed class UdpRelayUnderlayTests
{
    private const ulong HwA = 0x0248_4A00_0001_0001UL;
    private const ulong HwB = 0x0248_4A00_0001_0002UL;
    private const ulong HwSpoof = 0x0248_4A00_0001_0099UL;

    [Fact]
    public void UdpRelayProtocol_RoundTripsAllMessageKinds_And_RejectsMalformedNegativeControls()
    {
        // 1. Keepalive
        var ka = UdpRelayProtocol.EncodeKeepalive(HwA);
        Assert.Equal(UdpRelayProtocol.KeepaliveSize, ka.Length);
        Assert.True(UdpRelayProtocol.IsRelayEnvelope(ka));
        Assert.True(UdpRelayProtocol.TryDecodeKeepalive(ka, out var decKa));
        Assert.Equal(HwA, decKa.SrcHwAddr);

        // 2. EndpointObserve & EndpointReport (IPv4 and IPv6)
        var obs = UdpRelayProtocol.EncodeEndpointObserve(HwA, 0x1122_3344_5566_7788UL);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointObserve(obs, out var decObs));
        Assert.Equal(HwA, decObs.SrcHwAddr);
        Assert.Equal(0x1122_3344_5566_7788UL, decObs.Nonce);

        var epV4 = new IPEndPoint(IPAddress.Parse("203.0.113.42"), 51234);
        var repV4 = UdpRelayProtocol.EncodeEndpointReport(decObs.Nonce, epV4, activePeersHint: 7);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointReport(repV4, out var decRepV4));
        Assert.Equal(decObs.Nonce, decRepV4.EchoNonce);
        Assert.Equal(epV4, decRepV4.ObservedEndPoint);
        Assert.Equal(7u, decRepV4.ActivePeersHint);
        Assert.Equal(0xCB00_712Au, UdpRelayProtocol.TryExtractIPv4UInt32(decRepV4.ObservedEndPoint));

        var epV6 = new IPEndPoint(IPAddress.Parse("2001:db8::42"), 4318);
        var repV6 = UdpRelayProtocol.EncodeEndpointReport(99UL, epV6, activePeersHint: 2);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointReport(repV6, out var decRepV6));
        Assert.Equal(epV6, decRepV6.ObservedEndPoint);
        Assert.Equal(0u, UdpRelayProtocol.TryExtractIPv4UInt32(decRepV6.ObservedEndPoint));

        // 3. PunchCoordinate request & instruction
        var pReq = UdpRelayProtocol.EncodePunchRequest(HwA, HwB, 0xCAFE_BABE_0000_0001UL);
        Assert.True(UdpRelayProtocol.TryDecodePunchRequest(pReq, out var decPReq));
        Assert.Equal(HwA, decPReq.SrcHwAddr);
        Assert.Equal(HwB, decPReq.TargetHwAddr);
        Assert.Equal(0xCAFE_BABE_0000_0001UL, decPReq.PunchNonce);

        var pInst = UdpRelayProtocol.EncodePunchInstruction(HwB, HwA, 0xCAFE_BABE_0000_0001UL, epV4);
        Assert.True(UdpRelayProtocol.TryDecodePunchInstruction(pInst, out var decPInst));
        Assert.Equal(HwB, decPInst.PeerHwAddr);
        Assert.Equal(HwA, decPInst.RecipientHwAddr);
        Assert.Equal(epV4, decPInst.PeerEndPoint);

        // 4. RelayForward
        var opaque = Encoding.UTF8.GetBytes("OPAQUE-CIPHERTEXT-FRAME-PAYLOAD");
        var fwd = UdpRelayProtocol.EncodeRelayForward(hopLimit: 1, HwA, HwB, opaque);
        Assert.True(UdpRelayProtocol.TryDecodeRelayForward(fwd, out var decFwd));
        Assert.Equal((byte)1, decFwd.HopLimit);
        Assert.Equal(HwA, decFwd.SrcHwAddr);
        Assert.Equal(HwB, decFwd.DstHwAddr);
        Assert.Equal(opaque, decFwd.OpaquePayload.ToArray());

        // 5. HolePunchProbe
        var probe = UdpRelayProtocol.EncodeHolePunchProbe(HwA, HwB, 0x5555_6666_7777_8888UL, isAck: true);
        Assert.True(UdpRelayProtocol.TryDecodeHolePunchProbe(probe, out var decProbe));
        Assert.Equal(HwA, decProbe.SrcHwAddr);
        Assert.Equal(HwB, decProbe.DstHwAddr);
        Assert.Equal(0x5555_6666_7777_8888UL, decProbe.PunchNonce);
        Assert.True(decProbe.IsAck);

        // 6. Negative controls: sentinel/magic/version/reserved/truncated/wildcard/multicast-src MUST fail closed!
        var badSentinel = (byte[])ka.Clone();
        badSentinel[5] = 0x00;
        Assert.False(UdpRelayProtocol.IsRelayEnvelope(badSentinel));
        Assert.False(UdpRelayProtocol.TryDecodeKeepalive(badSentinel, out _));

        var badReserved = (byte[])fwd.Clone();
        badReserved[26] = 1;
        Assert.False(UdpRelayProtocol.TryDecodeRelayForward(badReserved, out _));

        var truncatedFwd = fwd[..^1];
        Assert.False(UdpRelayProtocol.TryDecodeRelayForward(truncatedFwd, out _));

        var badReportWildcard = (byte[])repV4.Clone();
        badReportWildcard.AsSpan(24, 4).Clear(); // 0.0.0.0
        Assert.False(UdpRelayProtocol.TryDecodeEndpointReport(badReportWildcard, out _));

        var badReportTrailingIpv4 = (byte[])repV4.Clone();
        badReportTrailingIpv4[30] = 0x01; // non-zero trailing byte for IPv4
        Assert.False(UdpRelayProtocol.TryDecodeEndpointReport(badReportTrailingIpv4, out _));

        var badProbeAck = (byte[])probe.Clone();
        badProbeAck[32] = 2; // invalid isAck
        Assert.False(UdpRelayProtocol.TryDecodeHolePunchProbe(badProbeAck, out _));

        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayProtocol.EncodeKeepalive(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayProtocol.EncodeKeepalive(NicConstants.BroadcastAddress));
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayProtocol.EncodeKeepalive(NicConstants.MulticastBitMask | 1UL));
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayProtocol.EncodePunchRequest(HwA, HwA, 1));
        Assert.Throws<ArgumentException>(() => UdpRelayProtocol.EncodeEndpointReport(1, new IPEndPoint(IPAddress.Any, 4318), 0));
    }

    [Fact]
    public async Task UdpEncapBackend_RelayObserve_RelayForward_HolePunchPromotion_And_AntiSpoofNegativeControls()
    {
        // Minimal loopback echo/stub relay socket validating real wire interaction with UdpEncapBackend!
        using var stubRelay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var relayEp = (IPEndPoint)stubRelay.Client.LocalEndPoint!;

        using var udpA = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0))
        {
            RelayKeepaliveInterval = TimeSpan.FromSeconds(10),
            PunchRequestCooldown = TimeSpan.FromMilliseconds(50),
        };
        using var udpB = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0))
        {
            RelayKeepaliveInterval = TimeSpan.FromSeconds(10),
            PunchRequestCooldown = TimeSpan.FromMilliseconds(50),
        };

        // Self-endpoint relay MUST be rejected!
        Assert.Throws<ArgumentException>(() => udpA.AddRelayEndPoint(udpA.LocalEndPoint));

        var receivedAtA = new List<(NicFrameHeader Hdr, byte[] Payload)>();
        var receivedAtB = new List<(NicFrameHeader Hdr, byte[] Payload)>();
        using var sigB = new ManualResetEventSlim(false);
        using var sigA = new ManualResetEventSlim(false);

        udpA.AttachEndpoint(HwA, 0, (h, p) =>
        {
            lock (receivedAtA)
            {
                receivedAtA.Add((h, p.ToArray()));
            }

            sigA.Set();
        });
        udpB.AttachEndpoint(HwB, 0, (h, p) =>
        {
            lock (receivedAtB)
            {
                receivedAtB.Add((h, p.ToArray()));
            }

            sigB.Set();
        });

        var peersOnStub = new Dictionary<ulong, IPEndPoint>();
        using var relayCts = new CancellationTokenSource();
        var relayLoop = Task.Run(async () =>
        {
            while (!relayCts.IsCancellationRequested)
            {
                UdpReceiveResult rx;
                try
                {
                    rx = await stubRelay.ReceiveAsync(relayCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    break;
                }

                if (!UdpRelayProtocol.TryPeekKind(rx.Buffer, out var kind, out _))
                {
                    continue;
                }

                if (kind == UdpRelayMessageKind.EndpointObserve && UdpRelayProtocol.TryDecodeEndpointObserve(rx.Buffer, out var obs))
                {
                    lock (peersOnStub)
                    {
                        peersOnStub[obs.SrcHwAddr] = rx.RemoteEndPoint;
                    }

                    var rep = UdpRelayProtocol.EncodeEndpointReport(obs.Nonce, rx.RemoteEndPoint, (uint)peersOnStub.Count);
                    await stubRelay.SendAsync(rep, rep.Length, rx.RemoteEndPoint).ConfigureAwait(false);
                }
                else if (kind == UdpRelayMessageKind.RelayForward && UdpRelayProtocol.TryDecodeRelayForward(rx.Buffer, out var env) && env.HopLimit > 0)
                {
                    IPEndPoint? dstEp = null;
                    lock (peersOnStub)
                    {
                        peersOnStub[env.SrcHwAddr] = rx.RemoteEndPoint;
                        peersOnStub.TryGetValue(env.DstHwAddr, out dstEp);
                    }

                    if (dstEp is not null)
                    {
                        var fwd = UdpRelayProtocol.EncodeRelayForward((byte)(env.HopLimit - 1), env.SrcHwAddr, env.DstHwAddr, env.OpaquePayload.Span);
                        await stubRelay.SendAsync(fwd, fwd.Length, dstEp).ConfigureAwait(false);
                    }
                }
                else if (kind == UdpRelayMessageKind.PunchCoordinate && UdpRelayProtocol.TryDecodePunchRequest(rx.Buffer, out var pr))
                {
                    IPEndPoint? srcEp = null;
                    IPEndPoint? dstEp = null;
                    lock (peersOnStub)
                    {
                        peersOnStub[pr.SrcHwAddr] = rx.RemoteEndPoint;
                        srcEp = rx.RemoteEndPoint;
                        peersOnStub.TryGetValue(pr.TargetHwAddr, out dstEp);
                    }

                    if (dstEp is not null)
                    {
                        var nonce = pr.PunchNonce != 0 ? pr.PunchNonce : 0xABCD_1234UL;
                        var instSrc = UdpRelayProtocol.EncodePunchInstruction(pr.TargetHwAddr, pr.SrcHwAddr, nonce, dstEp);
                        var instDst = UdpRelayProtocol.EncodePunchInstruction(pr.SrcHwAddr, pr.TargetHwAddr, nonce, srcEp);
                        await stubRelay.SendAsync(instSrc, instSrc.Length, srcEp).ConfigureAwait(false);
                        await stubRelay.SendAsync(instDst, instDst.Length, dstEp).ConfigureAwait(false);
                    }
                }
            }
        });

        try
        {
            // Disable auto hole-punch first so we verify Relayed delivery before explicit promotion!
            udpA.EnableHolePunching = false;
            udpB.EnableHolePunching = false;

            udpA.AddRelayEndPoint(relayEp);
            udpB.AddRelayEndPoint(relayEp);

            // Wait for EndpointObserve -> EndpointReport on BOTH!
            Assert.True(SpinWait.SpinUntil(() => udpA.ObservedReflexiveEndPoint is not null && udpB.ObservedReflexiveEndPoint is not null, TimeSpan.FromSeconds(5)));
            Assert.Equal(udpA.LocalEndPoint, udpA.ObservedReflexiveEndPoint);
            Assert.Equal(udpB.LocalEndPoint, udpB.ObservedReflexiveEndPoint);

            // Transmit unicast A -> B strictly through RelayForward (neither knows direct peer endpoint yet!)
            var payload1 = Encoding.UTF8.GetBytes("RELAYED-FRAME-1");
            var hdr1 = new NicFrameHeader(HwB, HwA, NicProtocolTags.Flip, (ushort)payload1.Length, NicFrameAttributes.None);
            Assert.Equal(TxStatus.Sent, udpA.Transmit(hdr1, payload1, 1));
            Assert.True(sigB.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(UdpPeerPathKind.Relayed, udpB.GetPeerPathKind(HwA));
            Assert.True(udpA.RelayedFramesSent >= 1);
            Assert.True(udpB.RelayedFramesReceived >= 1);

            // Negative control: forged HolePunchProbe ACK with wrong nonce MUST NOT promote HwA to direct!
            using var attacker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var forgedAck = UdpRelayProtocol.EncodeHolePunchProbe(HwA, HwB, 0xBAD0_0000_0000_0001UL, isAck: true);
            await attacker.SendAsync(forgedAck, forgedAck.Length, udpB.LocalEndPoint).ConfigureAwait(true);
            await Task.Delay(50).ConfigureAwait(true);
            Assert.Equal(UdpPeerPathKind.Relayed, udpB.GetPeerPathKind(HwA));
            Assert.Equal(0L, udpB.DirectPromotions);

            // Now enable hole punching and coordinate direct promotion!
            udpA.EnableHolePunching = true;
            udpB.EnableHolePunching = true;
            udpB.RequestHolePunch(HwA);

            Assert.True(SpinWait.SpinUntil(
                () => udpA.GetPeerPathKind(HwB) == UdpPeerPathKind.Direct && udpB.GetPeerPathKind(HwA) == UdpPeerPathKind.Direct,
                TimeSpan.FromSeconds(5)));
            Assert.True(udpA.DirectPromotions >= 1);
            Assert.True(udpB.DirectPromotions >= 1);

            // Post-promotion frame MUST travel DIRECT (RelayedFramesSent unchanged, DirectFramesSent incremented!)
            var relayedBefore = udpA.RelayedFramesSent;
            var directBefore = udpA.DirectFramesSent;
            sigB.Reset();
            var payload2 = Encoding.UTF8.GetBytes("DIRECT-AFTER-PROMOTE");
            var hdr2 = new NicFrameHeader(HwB, HwA, NicProtocolTags.Flip, (ushort)payload2.Length, NicFrameAttributes.None);
            Assert.Equal(TxStatus.Sent, udpA.Transmit(hdr2, payload2, 2));
            Assert.True(sigB.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(relayedBefore, udpA.RelayedFramesSent);
            Assert.Equal(directBefore + 1, udpA.DirectFramesSent);

            // Negative control: spoofed source IP/port claiming HwA while direct MUST NOT hijack udpB's direct route!
            var spoofDatagram = new byte[NicFrameHeader.ByteSize + 4];
            new NicFrameHeader(HwB, HwA, NicProtocolTags.Flip, 4, NicFrameAttributes.None).WriteTo(spoofDatagram);
            Encoding.ASCII.GetBytes("SPOF").CopyTo(spoofDatagram.AsSpan(NicFrameHeader.ByteSize));
            await attacker.SendAsync(spoofDatagram, spoofDatagram.Length, udpB.LocalEndPoint).ConfigureAwait(true);
            await Task.Delay(50).ConfigureAwait(true);
            Assert.True(udpB.TryGetPeerEndPoint(HwA, out var learnedA));
            Assert.Equal(udpA.LocalEndPoint, learnedA); // Still points to real udpA, NOT attacker!
            _ = HwSpoof;
        }
        finally
        {
            await relayCts.CancelAsync().ConfigureAwait(true);
            stubRelay.Dispose();
            await relayLoop.ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task UdpEncapBackend_SecurityAudit_Defect6And7_ActiveEchoRoamBlocked_ForgedReportRejected_LanProtected_And_ExpiredPruning()
    {
        // =========================================================================
        // A. LAN-mode (zero relays!) active-echo attacker CANNOT hijack live peerA!
        // =========================================================================
        using var udpA = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0))
        {
            DirectPeerLivenessWindow = TimeSpan.FromMilliseconds(120),
            PendingPunchTtl = TimeSpan.FromSeconds(5),
        };
        using var udpB = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0))
        {
            DirectPeerLivenessWindow = TimeSpan.FromMilliseconds(120),
            PendingPunchTtl = TimeSpan.FromSeconds(5),
        };

        using var sigB = new ManualResetEventSlim(false);
        udpA.AttachEndpoint(HwA, 0, (_, _) => { });
        udpB.AttachEndpoint(HwB, 0, (_, _) => sigB.Set());
        udpA.AddPeer(HwB, udpB.LocalEndPoint);
        udpB.AddPeer(HwA, udpA.LocalEndPoint);

        // Send a direct frame from A -> B so B records live direct RX from A (zero relays configured -> pure LAN mode!).
        var initPayload = Encoding.UTF8.GetBytes("LIVE-PEER-A");
        Assert.Equal(
            TxStatus.Sent,
            udpA.Transmit(new NicFrameHeader(HwB, HwA, NicProtocolTags.Flip, (ushort)initPayload.Length, NicFrameAttributes.None), initPayload, 1));
        Assert.True(sigB.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, udpB.ActiveRelayCount);

        // Launch an ACTIVE-ECHO attacker on its own UDP socket that reads and immediately echoes any HolePunchProbe!
        using var attacker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var attackCts = new CancellationTokenSource();
        var echoTask = Task.Run(async () =>
        {
            while (!attackCts.IsCancellationRequested)
            {
                try
                {
                    var rx = await attacker.ReceiveAsync(attackCts.Token).ConfigureAwait(false);
                    if (UdpRelayProtocol.TryDecodeHolePunchProbe(rx.Buffer, out var probe) && !probe.IsAck)
                    {
                        var ack = UdpRelayProtocol.EncodeHolePunchProbe(probe.DstHwAddr, probe.SrcHwAddr, probe.PunchNonce, isAck: true);
                        await attacker.SendAsync(ack, ack.Length, rx.RemoteEndPoint).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    break;
                }
            }
        });

        try
        {
            var spoofFrame = new byte[NicFrameHeader.ByteSize + 4];
            new NicFrameHeader(HwB, HwA, NicProtocolTags.Flip, 4, NicFrameAttributes.None).WriteTo(spoofFrame);
            Encoding.ASCII.GetBytes("EVIL").CopyTo(spoofFrame.AsSpan(NicFrameHeader.ByteSize));

            // Attack while live within DirectPeerLivenessWindow AND after DirectPeerLivenessWindow expires (peerA still answers liveness probes!).
            for (var round = 0; round < 6; round++)
            {
                await attacker.SendAsync(spoofFrame, spoofFrame.Length, udpB.LocalEndPoint).ConfigureAwait(true);
                await Task.Delay(40).ConfigureAwait(true);
            }

            Assert.True(udpB.TryGetPeerEndPoint(HwA, out var peerAEndpoint));
            Assert.Equal(udpA.LocalEndPoint, peerAEndpoint); // Still pinned to real live udpA, NEVER hijacked by active-echo attacker!
        }
        finally
        {
            await attackCts.CancelAsync().ConfigureAwait(true);
            attacker.Dispose();
            await echoTask.ConfigureAwait(true);
        }

        // =========================================================================
        // B. Forged EndpointReport (EchoNonce = 0 or unknown nonce) MUST be rejected!
        // =========================================================================
        using var stubRelay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var relayEp = (IPEndPoint)stubRelay.Client.LocalEndPoint!;
        using var udpC = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0))
        {
            RelayKeepaliveInterval = TimeSpan.FromSeconds(30),
            MaxLearnedPeers = 4,
            PendingPunchTtl = TimeSpan.FromMilliseconds(400),
        };
        udpC.AttachEndpoint(HwSpoof, 0, (_, _) => { });
        udpC.AddRelayEndPoint(relayEp);

        // Capture the genuine EndpointObserve emitted by AddRelayEndPoint!
        using var obsCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var obsRx = await stubRelay.ReceiveAsync(obsCts.Token).ConfigureAwait(true);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointObserve(obsRx.Buffer, out var genuineObs));

        var fakeReflexive = new IPEndPoint(IPAddress.Parse("203.0.113.99"), 9999);
        var forgedZeroNonce = UdpRelayProtocol.EncodeEndpointReport(0UL, fakeReflexive, 1);
        var forgedUnknownNonce = UdpRelayProtocol.EncodeEndpointReport(genuineObs.Nonce ^ 0xFFFFUL, fakeReflexive, 1);
        await stubRelay.SendAsync(forgedZeroNonce, forgedZeroNonce.Length, udpC.LocalEndPoint).ConfigureAwait(true);
        await stubRelay.SendAsync(forgedUnknownNonce, forgedUnknownNonce.Length, udpC.LocalEndPoint).ConfigureAwait(true);
        await Task.Delay(50).ConfigureAwait(true);
        Assert.Null(udpC.ObservedReflexiveEndPoint);
        Assert.Equal(0L, udpC.EndpointObserveResponses);

        // Genuine matching nonce succeeds once, and replaying it a second time with fakeReflexive is rejected!
        var genuineRep = UdpRelayProtocol.EncodeEndpointReport(genuineObs.Nonce, udpC.LocalEndPoint, 1);
        await stubRelay.SendAsync(genuineRep, genuineRep.Length, udpC.LocalEndPoint).ConfigureAwait(true);
        Assert.True(SpinWait.SpinUntil(() => udpC.EndpointObserveResponses == 1, TimeSpan.FromSeconds(5)));
        Assert.Equal(udpC.LocalEndPoint, udpC.ObservedReflexiveEndPoint);

        var replayRep = UdpRelayProtocol.EncodeEndpointReport(genuineObs.Nonce, fakeReflexive, 1);
        await stubRelay.SendAsync(replayRep, replayRep.Length, udpC.LocalEndPoint).ConfigureAwait(true);
        await Task.Delay(50).ConfigureAwait(true);
        Assert.Equal(1L, udpC.EndpointObserveResponses);
        Assert.Equal(udpC.LocalEndPoint, udpC.ObservedReflexiveEndPoint);

        // =========================================================================
        // C. Defect 7: Expired _pendingPunches are pruned BEFORE rejecting on capacity
        //    (symmetric CGNAT peers never permanently lock up hole-punching!)
        // =========================================================================
        using var blackhole = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var blackholeEp = (IPEndPoint)blackhole.Client.LocalEndPoint!;
        for (var i = 0; i < 16; i++)
        {
            var cgnatHw = 0x0248_4A00_0055_0001UL + (ulong)i;
            var inst = UdpRelayProtocol.EncodePunchInstruction(cgnatHw, HwSpoof, (ulong)(0x1000 + i), blackholeEp);
            await stubRelay.SendAsync(inst, inst.Length, udpC.LocalEndPoint).ConfigureAwait(true);
        }

        Assert.True(SpinWait.SpinUntil(() => udpC.PunchCoordinatesReceived >= 16, TimeSpan.FromSeconds(5)));

        // Wait past PendingPunchTtl (400 ms) so all 16 unanswered CGNAT punches expire, then punch real udpA!
        // Using 400 ms TTL (rather than 60 ms) prevents Coverlet CI instrumentation jitter from expiring
        // the legitimate udpC <-> udpA HolePunchProbe ACK round-trip.
        await Task.Delay(550).ConfigureAwait(true);
        udpA.AddPeer(HwSpoof, udpC.LocalEndPoint); // udpA will echo ACK to udpC's HolePunchProbe!
        var realInst = UdpRelayProtocol.EncodePunchInstruction(HwA, HwSpoof, 0xFACE_B00CUL, udpA.LocalEndPoint);
        await stubRelay.SendAsync(realInst, realInst.Length, udpC.LocalEndPoint).ConfigureAwait(true);

        Assert.True(
            SpinWait.SpinUntil(() => udpC.GetPeerPathKind(HwA) == UdpPeerPathKind.Direct, TimeSpan.FromSeconds(5)),
            "Expired CGNAT pending punches must be pruned so legitimate hole-punching is never permanently locked out.");

        // Defect 7: Rapid concurrent AddRelay + RemovePeer + Dispose never throws ObjectDisposedException or deadlocks!
        for (var i = 0; i < 8; i++)
        {
            using var transient = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
            transient.AttachEndpoint(HwA, 0, (_, _) => { });
            transient.AddRelayEndPoint(relayEp);
            transient.AddPeer(HwB, udpB.LocalEndPoint);
            Assert.True(transient.RemovePeer(HwB));
            transient.Dispose();
        }
    }
}
