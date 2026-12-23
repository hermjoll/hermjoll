using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Laeradr.Peripherals.Nic;
using Xunit;

namespace Laeradr.Peripherals.Tests;

/// <summary>
/// R9-06 unit &amp; loopback tests for <c>"HRLY"</c> v2 <c>(NetworkId, NetworkEpoch)</c> wire isolation,
/// anti-amplification <see cref="UdpRelayMessageKind.EpochMismatchAdvisory"/> framing, and
/// <see cref="UdpEncapBackend"/> cross-epoch quarantine (SPEC-GOV-PROTOCOL-RESET Sections 3.1 &amp; 3.2.B).
/// </summary>
public sealed class R906RelayEpochTests
{
    private const ulong HwA = 0x0248_4A00_0009_0001UL;
    private const ulong HwB = 0x0248_4A00_0009_0002UL;

    [Fact]
    public void HrlyV2_Codec_RoundTripsNetworkIdAndEpoch_EnforcesAntiAmplification_And_RejectsZeroDomain()
    {
        const uint customNet = UdpRelayProtocol.TestnetNetworkId;
        const uint epoch3 = 3u;
        var ep = new IPEndPoint(IPAddress.Parse("203.0.113.77"), 4318);
        var opaque = Encoding.UTF8.GetBytes("EPOCH-3-OPAQUE-CIPHERTEXT");

        // 1. All 7 operational kinds preserve (NetworkId, NetworkEpoch) bit-identically.
        var ka = UdpRelayProtocol.EncodeKeepalive(HwA, customNet, epoch3);
        Assert.Equal(UdpRelayProtocol.KeepaliveSize, ka.Length);
        Assert.True(UdpRelayProtocol.TryDecodeKeepalive(ka, out var dKa));
        Assert.Equal(customNet, dKa.NetworkId);
        Assert.Equal(epoch3, dKa.NetworkEpoch);

        var obs = UdpRelayProtocol.EncodeEndpointObserve(HwA, 0xAABB_CCDDUL, customNet, epoch3);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointObserve(obs, out var dObs));
        Assert.Equal(customNet, dObs.NetworkId);
        Assert.Equal(epoch3, dObs.NetworkEpoch);

        var rep = UdpRelayProtocol.EncodeEndpointReport(0xAABB_CCDDUL, ep, 4u, customNet, epoch3);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointReport(rep, out var dRep));
        Assert.Equal(customNet, dRep.NetworkId);
        Assert.Equal(epoch3, dRep.NetworkEpoch);

        var pReq = UdpRelayProtocol.EncodePunchRequest(HwA, HwB, 0x9988UL, customNet, epoch3);
        Assert.True(UdpRelayProtocol.TryDecodePunchRequest(pReq, out var dPReq));
        Assert.Equal(customNet, dPReq.NetworkId);
        Assert.Equal(epoch3, dPReq.NetworkEpoch);

        var pInst = UdpRelayProtocol.EncodePunchInstruction(HwB, HwA, 0x9988UL, ep, customNet, epoch3);
        Assert.True(UdpRelayProtocol.TryDecodePunchInstruction(pInst, out var dPInst));
        Assert.Equal(customNet, dPInst.NetworkId);
        Assert.Equal(epoch3, dPInst.NetworkEpoch);

        var fwd = UdpRelayProtocol.EncodeRelayForward(1, HwA, HwB, opaque, customNet, epoch3);
        Assert.True(UdpRelayProtocol.TryDecodeRelayForward(fwd, out var dFwd));
        Assert.Equal(customNet, dFwd.NetworkId);
        Assert.Equal(epoch3, dFwd.NetworkEpoch);
        Assert.Equal(opaque, dFwd.OpaquePayload.ToArray());

        var probe = UdpRelayProtocol.EncodeHolePunchProbe(HwA, HwB, 0x4455UL, isAck: false, customNet, epoch3);
        Assert.True(UdpRelayProtocol.TryDecodeHolePunchProbe(probe, out var dProbe));
        Assert.Equal(customNet, dProbe.NetworkId);
        Assert.Equal(epoch3, dProbe.NetworkEpoch);

        // 2. EpochMismatchAdvisory (20B) is strictly smaller than EVERY inbound request (>= 24B) -> < 1x anti-amplification!
        var adv = UdpRelayProtocol.EncodeEpochMismatchAdvisory(
            UdpRelayProtocol.DefaultNetworkId,
            relayNetworkEpoch: 2u,
            reasonCode: UdpRelayProtocol.ReasonNetworkEpochMismatch,
            flags: UdpRelayProtocol.AdvisoryFlagHasSunsetNotice);
        Assert.Equal(UdpRelayProtocol.EpochMismatchAdvisorySize, adv.Length);
        Assert.True(adv.Length < UdpRelayProtocol.KeepaliveSize);
        Assert.True(adv.Length < UdpRelayProtocol.EndpointObserveSize);
        Assert.True(adv.Length < UdpRelayProtocol.PunchRequestSize);
        Assert.True(adv.Length < UdpRelayProtocol.RelayForwardHeaderSize);
        Assert.True(UdpRelayProtocol.TryDecodeEpochMismatchAdvisory(adv, out var dAdv));
        Assert.Equal(UdpRelayProtocol.DefaultNetworkId, dAdv.RelayNetworkId);
        Assert.Equal(2u, dAdv.RelayNetworkEpoch);
        Assert.Equal(UdpRelayProtocol.ReasonNetworkEpochMismatch, dAdv.ReasonCode);
        Assert.Equal(UdpRelayProtocol.AdvisoryFlagHasSunsetNotice, dAdv.Flags);

        // 3. Negative controls: epoch 0, networkId 0, v1 header, unknown advisory flags/reason MUST fail closed!
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayProtocol.EncodeKeepalive(HwA, networkId: 0, networkEpoch: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayProtocol.EncodeKeepalive(HwA, networkId: customNet, networkEpoch: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayProtocol.EncodeEpochMismatchAdvisory(customNet, 0, UdpRelayProtocol.ReasonNetworkEpochMismatch));
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayProtocol.EncodeEpochMismatchAdvisory(customNet, 2, reasonCode: 0x9999));
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayProtocol.EncodeEpochMismatchAdvisory(customNet, 2, UdpRelayProtocol.ReasonNetworkEpochMismatch, flags: 0x0002));

        var badEpochKa = (byte[])ka.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badEpochKa.AsSpan(20, 4), 0u);
        Assert.False(UdpRelayProtocol.TryDecodeKeepalive(badEpochKa, out _));

        var badVerKa = (byte[])ka.Clone();
        badVerKa[4] = 1; // legacy v1 rejected fail-closed!
        Assert.False(UdpRelayProtocol.IsRelayEnvelope(badVerKa));
        Assert.False(UdpRelayProtocol.TryDecodeKeepalive(badVerKa, out _));

        var badAdvFlag = (byte[])adv.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badAdvFlag.AsSpan(18, 2), 0x0004);
        Assert.False(UdpRelayProtocol.TryDecodeEpochMismatchAdvisory(badAdvFlag, out _));
    }

    [Fact]
    public async Task UdpEncapBackend_DropsCrossEpochUnderlayFrames_And_RecordsEpochMismatchAdvisory()
    {
        // Reject invalid constructor epoch/networkId fail-closed.
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0), networkId: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0), networkEpoch: 0));

        // Default constructor uses Mainnet ("HMJ1") + Epoch 1 cleanly (backward-compatible with NativeDesktop / R8-13!).
        using var defaultBackend = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        Assert.Equal(UdpRelayProtocol.DefaultNetworkId, defaultBackend.NetworkId);
        Assert.Equal(UdpRelayProtocol.DefaultNetworkEpoch, defaultBackend.NetworkEpoch);

        // Spin up a stub relay acting as Epoch 2 while udpClient runs on Epoch 1.
        using var stubEpoch2Relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var relayEp = (IPEndPoint)stubEpoch2Relay.Client.LocalEndPoint!;

        using var udpClient = new UdpEncapBackend(
            new IPEndPoint(IPAddress.Loopback, 0),
            networkId: UdpRelayProtocol.DefaultNetworkId,
            networkEpoch: 1u)
        {
            RelayKeepaliveInterval = TimeSpan.FromSeconds(30),
        };

        var deliveredFrames = 0;
        udpClient.AttachEndpoint(HwA, 0, (_, _) => Interlocked.Increment(ref deliveredFrames));
        udpClient.AddRelayEndPoint(relayEp);

        // Verify client sent EndpointObserve tagged with Epoch 1.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var obsRx = await stubEpoch2Relay.ReceiveAsync(cts.Token).ConfigureAwait(true);
        Assert.True(UdpRelayProtocol.TryDecodeEndpointObserve(obsRx.Buffer, out var obs));
        Assert.Equal(UdpRelayProtocol.DefaultNetworkId, obs.NetworkId);
        Assert.Equal(1u, obs.NetworkEpoch);

        // 1. Relay sends a cross-epoch (Epoch 2) EndpointReport and RelayForward -> client MUST drop both!
        var crossRep = UdpRelayProtocol.EncodeEndpointReport(obs.Nonce, udpClient.LocalEndPoint, 1u, UdpRelayProtocol.DefaultNetworkId, networkEpoch: 2u);
        var innerFrame = new byte[NicFrameHeader.ByteSize + 8];
        new NicFrameHeader(HwA, HwB, NicProtocolTags.Flip, 8, NicFrameAttributes.None).WriteTo(innerFrame);
        Encoding.ASCII.GetBytes("EPOCH2!!").CopyTo(innerFrame.AsSpan(NicFrameHeader.ByteSize));
        var crossFwd = UdpRelayProtocol.EncodeRelayForward(0, HwB, HwA, innerFrame, UdpRelayProtocol.DefaultNetworkId, networkEpoch: 2u);

        await stubEpoch2Relay.SendAsync(crossRep, crossRep.Length, udpClient.LocalEndPoint).ConfigureAwait(true);
        await stubEpoch2Relay.SendAsync(crossFwd, crossFwd.Length, udpClient.LocalEndPoint).ConfigureAwait(true);

        Assert.True(SpinWait.SpinUntil(() => udpClient.CrossEpochDatagramsDropped >= 2, TimeSpan.FromSeconds(5)));
        Assert.Null(udpClient.ObservedReflexiveEndPoint);
        Assert.Equal(0, Volatile.Read(ref deliveredFrames));

        // 2. Negative controls (Pass-1 Finding 8): self-contradictory advisories MUST be rejected!
        var sameDomainAdv = UdpRelayProtocol.EncodeEpochMismatchAdvisory(
            UdpRelayProtocol.DefaultNetworkId,
            relayNetworkEpoch: 1u, // matches client's Epoch 1!
            reasonCode: UdpRelayProtocol.ReasonNetworkEpochMismatch);
        var contradictingNetIdReason = UdpRelayProtocol.EncodeEpochMismatchAdvisory(
            UdpRelayProtocol.DefaultNetworkId, // matches client's HMJ1!
            relayNetworkEpoch: 2u,
            reasonCode: UdpRelayProtocol.ReasonNetworkIdMismatch);
        var contradictingEpochReason = UdpRelayProtocol.EncodeEpochMismatchAdvisory(
            UdpRelayProtocol.TestnetNetworkId,
            relayNetworkEpoch: 1u, // matches client's Epoch 1!
            reasonCode: UdpRelayProtocol.ReasonNetworkEpochMismatch);

        await stubEpoch2Relay.SendAsync(sameDomainAdv, sameDomainAdv.Length, udpClient.LocalEndPoint).ConfigureAwait(true);
        await stubEpoch2Relay.SendAsync(contradictingNetIdReason, contradictingNetIdReason.Length, udpClient.LocalEndPoint).ConfigureAwait(true);
        await stubEpoch2Relay.SendAsync(contradictingEpochReason, contradictingEpochReason.Length, udpClient.LocalEndPoint).ConfigureAwait(true);
        await Task.Delay(75).ConfigureAwait(true);
        Assert.Equal(0L, udpClient.EpochMismatchAdvisoriesReceived);
        Assert.Null(udpClient.LastEpochMismatchAdvisory);

        // 3. Valid EpochMismatchAdvisory (Epoch 2, HAS_SUNSET_NOTICE) -> client records advisory cleanly!
        var advisory = UdpRelayProtocol.EncodeEpochMismatchAdvisory(
            UdpRelayProtocol.DefaultNetworkId,
            relayNetworkEpoch: 2u,
            reasonCode: UdpRelayProtocol.ReasonNetworkEpochMismatch,
            flags: UdpRelayProtocol.AdvisoryFlagHasSunsetNotice);
        await stubEpoch2Relay.SendAsync(advisory, advisory.Length, udpClient.LocalEndPoint).ConfigureAwait(true);

        Assert.True(SpinWait.SpinUntil(() => udpClient.EpochMismatchAdvisoriesReceived >= 1, TimeSpan.FromSeconds(5)));
        Assert.NotNull(udpClient.LastEpochMismatchAdvisory);
        Assert.Equal(2u, udpClient.LastEpochMismatchAdvisory!.Value.RelayNetworkEpoch);
        Assert.Equal(UdpRelayProtocol.ReasonNetworkEpochMismatch, udpClient.LastEpochMismatchAdvisory.Value.ReasonCode);
        Assert.Equal(UdpRelayProtocol.AdvisoryFlagHasSunsetNotice, udpClient.LastEpochMismatchAdvisory.Value.Flags);
    }
}
