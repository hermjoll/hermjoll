using System.Buffers.Binary;
using System.Net;
using System.Text;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Peripherals.Tests;

public sealed class NicEdgeActorTests
{
    private const ulong AddrA = 0x0000_AABB_CCDD_0001UL;
    private const ulong AddrB = 0x0000_AABB_CCDD_0002UL;
    private const ulong AddrC = 0x0000_AABB_CCDD_0003UL;

    private static (PeripheralBus Bus, CapabilityToken CapA, CapabilityToken CapB, NicEdgeActor NicA, NicEdgeActor NicB, VirtualSwitchBackend Switch) SetupVirtualSwitchPair(
        IFaultInjector? faults = null)
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock, faults);
        var vswitch = new VirtualSwitchBackend(faults);

        var nicA = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), AddrA, bus.Buffers, clock, vswitch, edgeTileId: 0, name: "NicA");
        var nicB = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), AddrB, bus.Buffers, clock, vswitch, edgeTileId: 1, name: "NicB");

        var dA = bus.AttachPeripheral(nicA);
        var dB = bus.AttachPeripheral(nicB);
        var cA = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: dA.DeviceId);
        var cB = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: dB.DeviceId);
        Assert.True(CapabilityToken.TryReadFrom(cA.PayloadBytes.Span, out var capA));
        Assert.True(CapabilityToken.TryReadFrom(cB.PayloadBytes.Span, out var capB));
        return (bus, capA, capB, nicA, nicB, vswitch);
    }

    private static BufferCap AllocNicBuf(PeripheralBus bus, CapabilityToken nicCap, ulong size = 1536)
    {
        var resp = bus.Send(nicCap, NicCommandIds.AllocPacketBuffer, argument: size);
        Assert.True(resp.Succeeded);
        Assert.True(BufferCap.TryReadFrom(resp.PayloadBytes.Span, out var cap));
        return cap;
    }

    [Fact]
    public void Nic_Info_ConfigureAdmin_BufferOffsetHeadroom_InlineFastPath_And_DrainRxBuffers()
    {
        var (bus, capA, capB, nicA, nicB, _) = SetupVirtualSwitchPair();
        var sinkB = bus.RegisterSink(73_000);

        var info = NicInfo.Decode(bus.Send(capA, NicCommandIds.GetNicInfo).PayloadBytes.Span);
        Assert.Equal(AddrA, info.HwAddr);
        Assert.Equal(NicConstants.DefaultMtu, info.ActiveMtu);
        Assert.Equal(NicConstants.MaxJumboMtu, info.MaxMtu);
        Assert.True(info.LinkUp);

        // ConfigureNic requires Admin permission
        var writeOnly = capA.Attenuate(CapPermissions.Send | CapPermissions.Write | CapPermissions.Read);
        var denied = bus.Send(writeOnly, NicCommandIds.ConfigureNic, payload: new NicConfig(2048, NicConfig.KeepPromiscuous, 0).Encode());
        Assert.False(denied.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, denied.ErrorCode);

        // Invalid MTU (< 256 or > 9000) fails with InvalidArgument
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(capA, NicCommandIds.ConfigureNic, payload: new NicConfig(128, 255, 0).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(capA, NicCommandIds.ConfigureNic, payload: new NicConfig(9001, 255, 0).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(capA, NicCommandIds.ConfigureNic, payload: new NicConfig(0, 255, 65).Encode()).ErrorCode);

        // Valid jumbo MTU 4096 + inline threshold 32
        Assert.True(bus.Send(capA, NicCommandIds.ConfigureNic, payload: new NicConfig(4096, 1, 32).Encode()).Succeeded);
        Assert.True(bus.Send(capB, NicCommandIds.ConfigureNic, payload: new NicConfig(4096, 0, 32).Encode()).Succeeded);
        Assert.Equal((ushort)4096, nicA.ActiveMtu);
        Assert.True(nicA.Promiscuous);

        // Subscribe B and post 2 RX buffers
        Assert.True(bus.Send(capB, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.All, 16), sinkB.ToBytes()).Succeeded);
        var rx1 = AllocNicBuf(bus, capB, 4096);
        var rx2 = AllocNicBuf(bus, capB, 4096);
        Assert.True(bus.Send(capB, NicCommandIds.PostRxBuffer, payload: rx1.ToBytes()).Succeeded);
        Assert.True(bus.Send(capB, NicCommandIds.PostRxBuffer, payload: rx2.ToBytes()).Succeeded);
        Assert.Equal(2, nicB.RxPoolDepth);

        // TransmitBuffer with arbitrary non-64-byte payload_offset headroom (offset = 17, length = 100)
        var txBuf = AllocNicBuf(bus, capA, 4096);
        var payload = new byte[100];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(0xA0 + (i & 0x3F));
        }

        Assert.True(bus.Buffers.TryWriteComputeBytes(txBuf, offset: 17, payload, out _));
        var txResp = bus.Send(
            capA,
            NicCommandIds.TransmitBuffer,
            payload: new TransmitBufferRequest(txBuf, new TxMeta(AddrB, NicProtocolTags.Flip, PayloadOffset: 17, PayloadLength: 100)).Encode());
        Assert.True(txResp.Succeeded);
        var txResult = TxResult.Decode(txResp.PayloadBytes.Span);
        Assert.Equal(TxStatus.Sent, txResult.Status);
        Assert.Equal(txBuf, txResult.Buffer);

        var received = bus.DrainSinkEvents(73_000);
        Assert.Single(received);
        Assert.Equal(NicEventTag.RxBufferFrame, received[0].EventTag);
        var rxEvt = RxBufferFrameEvent.Decode(received[0].Payload.Span);
        Assert.Equal(AddrA, rxEvt.Header.SrcAddr);
        Assert.Equal(AddrB, rxEvt.Header.DstAddr);
        Assert.Equal(NicProtocolTags.Flip, rxEvt.Header.ProtocolTag);
        Assert.Equal((ushort)100, rxEvt.Header.PayloadLength);
        var receivedBytes = new byte[100];
        Assert.True(bus.Buffers.TryReadComputeBytes(rxEvt.Buffer, 0, receivedBytes, out _));
        Assert.Equal(payload, receivedBytes);

        // Inline fast path (<= 32 bytes -> RxInlineFrame without consuming rx2!)
        var tiny = Encoding.UTF8.GetBytes("FLIP-HELLO");
        var inlinePayload = new byte[TxMeta.ByteSize + tiny.Length];
        new TxMeta(AddrB, NicProtocolTags.LinkDiscovery, 0, (ushort)tiny.Length).WriteTo(inlinePayload);
        tiny.CopyTo(inlinePayload.AsSpan(TxMeta.ByteSize));
        var inlineResp = bus.Send(capA, NicCommandIds.TransmitInline, payload: inlinePayload);
        Assert.True(inlineResp.Succeeded);
        Assert.Equal(TxStatus.Sent, TxInlineResult.Decode(inlineResp.PayloadBytes.Span).Status);

        var inlineRx = bus.DrainSinkEvents(73_000);
        Assert.Single(inlineRx);
        Assert.Equal(NicEventTag.RxInlineFrame, inlineRx[0].EventTag);
        var rxInlineEvt = RxInlineFrameEvent.Decode(inlineRx[0].Payload.Span);
        Assert.Equal(tiny, rxInlineEvt.Payload.ToArray());
        Assert.Equal(1, nicB.RxPoolDepth); // rx2 still untouched!

        // DrainRxBuffers returns rx2 cleanly to ComputeOwned
        var drainResp = bus.Send(capB, NicCommandIds.DrainRxBuffers, argument: 0);
        Assert.True(drainResp.Succeeded);
        Assert.Equal(1U, BinaryPrimitives.ReadUInt32LittleEndian(drainResp.PayloadBytes.Span[0..4]));
        Assert.True(BufferCap.TryReadFrom(drainResp.PayloadBytes.Span[4..], out var drainedCap));
        Assert.Equal(rx2, drainedCap);
        Assert.Equal(0, nicB.RxPoolDepth);
        Assert.True(bus.Buffers.TryGetComputeSpan(drainedCap, requireWrite: true, out _, out _));

        // Free buffers cleanly
        Assert.True(bus.Send(capA, NicCommandIds.FreePacketBuffer, payload: txBuf.ToBytes()).Succeeded);
        Assert.True(bus.Send(capB, NicCommandIds.FreePacketBuffer, payload: rx1.ToBytes()).Succeeded);
        Assert.True(bus.Send(capB, NicCommandIds.FreePacketBuffer, payload: rx2.ToBytes()).Succeeded);
    }

    [Fact]
    public void NegativeControls_MtuExceeded_SmallRxBuffer_CreditExhaustion_And_RxPoolExhaustion()
    {
        var (bus, capA, capB, _, nicB, _) = SetupVirtualSwitchPair();
        var sinkB = bus.RegisterSink(73_010);

        var txBuf = AllocNicBuf(bus, capA, 2048);

        // 1. Transmitting payload_length > active_mtu (1500) MUST fail with InvalidArgument without leaking txBuf!
        var mtuErr = bus.Send(
            capA,
            NicCommandIds.TransmitBuffer,
            payload: new TransmitBufferRequest(txBuf, new TxMeta(AddrB, NicProtocolTags.Flip, 0, 1501)).Encode());
        Assert.False(mtuErr.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, mtuErr.ErrorCode);
        Assert.True(bus.Buffers.TryGetComputeSpan(txBuf, true, out _, out _)); // NOT leaked!

        // 2. BufferFault when payload_offset + payload_length > buf.ByteLength
        var offErr = bus.Send(
            capA,
            NicCommandIds.TransmitBuffer,
            payload: new TransmitBufferRequest(txBuf, new TxMeta(AddrB, NicProtocolTags.Flip, 1500, 1000)).Encode());
        Assert.False(offErr.Succeeded);
        Assert.Equal(HardwareErrorCodes.BufferFault, offErr.ErrorCode);

        // 3. Posting an RX BufferCap smaller than active_mtu MUST fail with BufferFault
        Assert.True(bus.Send(capB, NicCommandIds.ConfigureNic, payload: new NicConfig(2048, 255, 0).Encode()).Succeeded);
        Assert.True(bus.Buffers.TryAllocate(nicB.ActorId, 1024, CapPermissions.Read | CapPermissions.Write, nicB.MaxBufferBytes, out var smallRx, out _));
        var smallRxErr = bus.Send(capB, NicCommandIds.PostRxBuffer, payload: smallRx.ToBytes());
        Assert.False(smallRxErr.Succeeded);
        Assert.Equal(HardwareErrorCodes.BufferFault, smallRxErr.ErrorCode);

        // Restore MTU to 1500 for drop tests
        Assert.True(bus.Send(capB, NicCommandIds.ConfigureNic, payload: new NicConfig(1500, 255, 0).Encode()).Succeeded);

        // 4. Spec negative control: 10 frames when credits == 3 (ample RX buffers) -> 3 delivered, rx_dropped_no_credit == 7!
        Assert.True(bus.Send(capB, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.RxFrames, 3), sinkB.ToBytes()).Succeeded);
        for (var i = 0; i < 12; i++)
        {
            var buf = AllocNicBuf(bus, capB, 1536);
            Assert.True(bus.Send(capB, NicCommandIds.PostRxBuffer, payload: buf.ToBytes()).Succeeded);
        }

        for (var i = 0; i < 10; i++)
        {
            Assert.True(bus.Send(
                capA,
                NicCommandIds.TransmitBuffer,
                payload: new TransmitBufferRequest(txBuf, new TxMeta(AddrB, NicProtocolTags.Flip, 0, 128)).Encode()).Succeeded);
        }

        Assert.Equal(3, bus.DrainSinkEvents(73_010).Count);
        var stats1 = NicStats.Decode(bus.Send(capB, NicCommandIds.GetNicStats).PayloadBytes.Span);
        Assert.Equal(3UL, stats1.RxFrames);
        Assert.Equal(7UL, stats1.RxDroppedNoCredit);
        Assert.Equal(0UL, stats1.RxDroppedNoBuffer);

        // 5. Spec negative control: 10 frames when rx_pool_depth == 2 (ample credits) -> 2 delivered, rx_dropped_no_buffer == 8!
        Assert.True(bus.Send(capB, NicCommandIds.DrainRxBuffers, argument: 0).Succeeded);
        Assert.True(bus.Send(capB, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(NicStreamMask.RxFrames, 20)).Succeeded);
        for (var i = 0; i < 2; i++)
        {
            var buf = AllocNicBuf(bus, capB, 1536);
            Assert.True(bus.Send(capB, NicCommandIds.PostRxBuffer, payload: buf.ToBytes()).Succeeded);
        }

        for (var i = 0; i < 10; i++)
        {
            Assert.True(bus.Send(
                capA,
                NicCommandIds.TransmitBuffer,
                payload: new TransmitBufferRequest(txBuf, new TxMeta(AddrB, NicProtocolTags.Flip, 0, 128)).Encode()).Succeeded);
        }

        var batch2 = bus.DrainSinkEvents(73_010);
        Assert.Equal(2, batch2.Count);
        Assert.Equal(7U, RxBufferFrameEvent.Decode(batch2[0].Payload.Span).DroppedSinceLast);
        var stats2 = NicStats.Decode(bus.Send(capB, NicCommandIds.GetNicStats).PayloadBytes.Span);
        Assert.Equal(5UL, stats2.RxFrames);
        Assert.Equal(8UL, stats2.RxDroppedNoBuffer);
    }

    [Fact]
    public void VirtualSwitch_FaultInjection_Drop_Reorder_Delay_Partition_Heal_And_Broadcast()
    {
        var faults = new DeterministicFaultInjector();
        var (bus, capA, capB, _, nicB, vswitch) = SetupVirtualSwitchPair(faults);
        var sinkB = bus.RegisterSink(73_020);
        Assert.True(bus.Send(capB, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.All, 32), sinkB.ToBytes()).Succeeded);
        for (var i = 0; i < 12; i++)
        {
            Assert.True(bus.Send(capB, NicCommandIds.PostRxBuffer, payload: AllocNicBuf(bus, capB, 1536).ToBytes()).Succeeded);
        }

        var txBuf = AllocNicBuf(bus, capA, 1536);
        void SendTagged(byte tag, ulong dst = AddrB)
        {
            Assert.True(bus.Buffers.TryWriteComputeBytes(txBuf, 0, [tag], out _));
            Assert.True(bus.Send(
                capA,
                NicCommandIds.TransmitBuffer,
                payload: new TransmitBufferRequest(txBuf, new TxMeta(dst, NicProtocolTags.Flip, 0, 1)).Encode()).Succeeded);
        }

        // Drop sequence 2, reorder sequence 3 (so 4 arrives BEFORE 3!), delay sequence 5 by 2 steps!
        faults.DropFrameSequence(2);
        faults.ReorderFrameSequence(3);
        faults.DelayIo(edgeTileId: 0, requestSequence: 5, delaySteps: 2);

        SendTagged(1); // seq 1 -> delivered immediately
        SendTagged(2); // seq 2 -> dropped!
        SendTagged(3); // seq 3 -> held back for reorder
        SendTagged(4); // seq 4 -> delivered, then seq 3 delivered!
        SendTagged(5); // seq 5 -> delayed 2 steps

        var beforeStep = bus.DrainSinkEvents(73_020);
        Assert.Equal(3, beforeStep.Count);
        Assert.Equal((byte)1, ReadFirstByte(bus, beforeStep[0]));
        Assert.Equal((byte)4, ReadFirstByte(bus, beforeStep[1]));
        Assert.Equal((byte)3, ReadFirstByte(bus, beforeStep[2]));

        Assert.Equal(0, vswitch.StepSwitch());
        Assert.Equal(1, vswitch.StepSwitch());
        var afterDelay = bus.DrainSinkEvents(73_020);
        Assert.Single(afterDelay);
        Assert.Equal((byte)5, ReadFirstByte(bus, afterDelay[0]));

        // Partition blocks traffic; Heal restores it
        vswitch.Partition([AddrA], [AddrB]);
        Assert.True(vswitch.IsPartitioned(AddrA, AddrB));
        SendTagged(6);
        Assert.Empty(bus.DrainSinkEvents(73_020));
        vswitch.Heal();
        SendTagged(7, NicConstants.BroadcastAddress);
        var bcast = bus.DrainSinkEvents(73_020);
        Assert.Single(bcast);
        Assert.Equal((byte)7, ReadFirstByte(bus, bcast[0]));

        // LinkStateChanged event delivery
        nicB.SetLinkState(false);
        nicB.SetLinkState(true, 25_000);
        var linkEvents = bus.DrainSinkEvents(73_020);
        Assert.Equal(2, linkEvents.Count);
        Assert.False(LinkStateChangedEvent.Decode(linkEvents[0].Payload.Span).LinkUp);
        var upEvt = LinkStateChangedEvent.Decode(linkEvents[1].Payload.Span);
        Assert.True(upEvt.LinkUp);
        Assert.Equal(25_000U, upEvt.LinkSpeedMbps);
    }

    [Fact]
    public async Task UdpEncapBackend_RealLoopback_RoundTripsFlipFrameBitIdentically()
    {
        using var udpA = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        using var udpB = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        udpA.AddPeer(AddrC, udpB.LocalEndPoint);
        udpB.AddPeer(AddrA, udpA.LocalEndPoint);

        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var nicA = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), AddrA, bus.Buffers, clock, udpA, edgeTileId: 0, name: "UdpNicA");
        var nicC = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), AddrC, bus.Buffers, clock, udpB, edgeTileId: 1, name: "UdpNicC");
        var dA = bus.AttachPeripheral(nicA);
        var dC = bus.AttachPeripheral(nicC);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dA.DeviceId).PayloadBytes.Span, out var capA));
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dC.DeviceId).PayloadBytes.Span, out var capC));

        using var receivedSignal = new ManualResetEventSlim(false);
        var sinkC = bus.RegisterSink(73_050, onEvent: _ => receivedSignal.Set());
        Assert.True(bus.Send(capC, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.RxFrames, 8), sinkC.ToBytes()).Succeeded);

        var rxBuf = AllocNicBuf(bus, capC, 1536);
        Assert.True(bus.Send(capC, NicCommandIds.PostRxBuffer, payload: rxBuf.ToBytes()).Succeeded);

        var txBuf = AllocNicBuf(bus, capA, 1536);
        var expectedPayload = Encoding.UTF8.GetBytes("HERMJOLL-REAL-UDP-LOOPBACK-FRAME-0x88F0");
        Assert.True(bus.Buffers.TryWriteComputeBytes(txBuf, 0, expectedPayload, out _));

        var txResp = bus.Send(
            capA,
            NicCommandIds.TransmitBuffer,
            payload: new TransmitBufferRequest(txBuf, new TxMeta(AddrC, NicProtocolTags.Flip, 0, (ushort)expectedPayload.Length)).Encode());
        Assert.True(txResp.Succeeded);

        var arrived = await Task.Run(() => receivedSignal.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(arrived, "UDP loopback frame did not arrive within timeout.");

        var events = bus.DrainSinkEvents(73_050);
        Assert.Single(events);
        var rxEvt = RxBufferFrameEvent.Decode(events[0].Payload.Span);
        Assert.Equal(AddrA, rxEvt.Header.SrcAddr);
        Assert.Equal(AddrC, rxEvt.Header.DstAddr);
        Assert.Equal(NicProtocolTags.Flip, rxEvt.Header.ProtocolTag);
        Assert.Equal((ushort)expectedPayload.Length, rxEvt.Header.PayloadLength);

        var actualPayload = new byte[expectedPayload.Length];
        Assert.True(bus.Buffers.TryReadComputeBytes(rxEvt.Buffer, 0, actualPayload, out _));
        Assert.Equal(expectedPayload, actualPayload);
    }

    private static byte ReadFirstByte(PeripheralBus bus, PushedHardwareEvent evt)
    {
        var rx = RxBufferFrameEvent.Decode(evt.Payload.Span);
        Span<byte> b = stackalloc byte[1];
        Assert.True(bus.Buffers.TryReadComputeBytes(rx.Buffer, 0, b, out _));
        return b[0];
    }
}
