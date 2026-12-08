using System.Net;
using Hermjoll.HardwareNetwork.Tests.VirtualNet;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Xunit;

namespace Hermjoll.HardwareNetwork.Tests.E2E;

public sealed class AuditRegressionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void NicFlipUnderlay_RepeatedSubscribeAndDispose_UnsubscribesAllStreamsAndZeroBufferLeaks()
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var vswitch = new VirtualSwitchBackend();

        const ulong addrA = 0x0000_AA00_0000_0001UL;
        const ulong addrB = 0x0000_AA00_0000_0002UL;
        var nicA = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), addrA, bus.Buffers, clock, vswitch, edgeTileId: 0);
        var nicB = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), addrB, bus.Buffers, clock, vswitch, edgeTileId: 1);

        var descA = bus.AttachPeripheral(nicA);
        var descB = bus.AttachPeripheral(nicB);
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: descA.DeviceId).PayloadBytes.Span, out var capA));
        Assert.True(CapabilityToken.TryReadFrom(bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: descB.DeviceId).PayloadBytes.Span, out var capB));

        using var peerUnderlay = new NicFlipUnderlay(bus, capB, sinkActorId: 76_000);

        // Repeat 6 full subscribe -> transmit -> receive -> Dispose cycles on the SAME NIC
        // (exercises subscription IDs 1..6, catching any misuse of _subscriptionId vs NicStreamMask.All).
        for (var cycle = 0; cycle < 6; cycle++)
        {
            var receivedCount = 0;
            var sinkId = (uint)(76_100 + cycle);
            using (var underlayA = new NicFlipUnderlay(bus, capA, sinkActorId: sinkId, rxPoolSize: 8, initialTxPoolSize: 2))
            {
                Assert.True(nicA.Subscription.IsSubscribed);
                Assert.Equal(NicStreamMask.All, nicA.Subscription.SubscribedMask);
                Assert.True(bus.Buffers.GetDeviceAllocatedBytes(nicA.ActorId) > 0);

                underlayA.DatagramReceived += (_, _) => receivedCount++;
                peerUnderlay.Send(underlayA.LocalEndpoint, "ping-cycle"u8);
                underlayA.Send(peerUnderlay.LocalEndpoint, "pong-cycle"u8);
                Assert.Equal(1, receivedCount);

                // Explicit dispose + idempotent second dispose inside using block.
                underlayA.Dispose();
                Assert.False(nicA.Subscription.IsSubscribed);
                Assert.Equal(0U, nicA.Subscription.SubscribedMask);
                Assert.Equal(0, nicA.RxPoolDepth);
                Assert.Equal(0UL, bus.Buffers.GetDeviceAllocatedBytes(nicA.ActorId));
            }
        }

        // Clean up peer underlay too.
        peerUnderlay.Dispose();
        Assert.False(nicB.Subscription.IsSubscribed);
        Assert.Equal(0UL, bus.Buffers.GetDeviceAllocatedBytes(nicB.ActorId));
    }

    [Fact]
    public async Task VirtualHardwareNode_Dispose_DetachesNicFromSwitch_Unsubscribes_And_ReclaimsAllBuffers()
    {
        var vswitch = new VirtualSwitchBackend();
        var clock = new VirtualNetworkClock();
        var rng = new DeterministicNetworkRng(0xA0D1_7001UL);

        var nodeA = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
            HwAddr: 0x0000_BB00_0000_0001UL,
            LinkBackend: vswitch,
            NetworkClock: clock,
            NetworkRng: rng,
            Name: "AuditNodeA"));
        var nodeB = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
            HwAddr: 0x0000_BB00_0000_0002UL,
            LinkBackend: vswitch,
            NetworkClock: clock,
            NetworkRng: rng,
            Name: "AuditNodeB"));

        try
        {
            Assert.Equal(2, vswitch.AttachedPortCount);
            Assert.True(nodeA.Nic.Subscription.IsSubscribed);
            Assert.True(nodeA.Bus.Buffers.GetDeviceAllocatedBytes(nodeA.Nic.ActorId) > 0);

            var block = HermjollObject.CreateRawLeaf("audit-lifecycle-check"u8);
            nodeA.Cache.PutLocal(block);

            var session = await nodeB.FlipNode.ConnectAsync(nodeA.L2Endpoint).WaitAsync(TestTimeout).ConfigureAwait(true);
            Assert.Equal(nodeA.FlipNode.NodeId, session.RemoteNodeId);
            var fetched = await nodeB.Cache.GetAsync(block.Hash).WaitAsync(TestTimeout).ConfigureAwait(true);
            Assert.NotNull(fetched);

            // Disposing nodeA must unsubscribe its NIC, reclaim all NIC BufferCaps, and detach its port from VirtualSwitchBackend!
            nodeA.Dispose();
            nodeA.Dispose(); // idempotent
            Assert.False(nodeA.Nic.Subscription.IsSubscribed);
            Assert.Equal(0UL, nodeA.Bus.Buffers.GetDeviceAllocatedBytes(nodeA.Nic.ActorId));
            Assert.Equal(1, vswitch.AttachedPortCount);

            nodeB.Dispose();
            Assert.False(nodeB.Nic.Subscription.IsSubscribed);
            Assert.Equal(0UL, nodeB.Bus.Buffers.GetDeviceAllocatedBytes(nodeB.Nic.ActorId));
            Assert.Equal(0, vswitch.AttachedPortCount);
        }
        finally
        {
            nodeA.Dispose();
            nodeB.Dispose();
        }
    }

    [Fact]
    public async Task UdpEncapBackend_ConcurrentTrafficAndDispose_ZeroBufferCapLeaks()
    {
        const ulong txAddr = 0x0000_CC00_0000_0001UL;
        const ulong rxAddr = 0x0000_CC00_0000_0002UL;

        using var txBackend = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        using var rxBackend = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        txBackend.AddPeer(rxAddr, rxBackend.LocalEndPoint);
        rxBackend.AddPeer(txAddr, txBackend.LocalEndPoint);

        var txClock = new ClockEdgeActor();
        var txBus = new PeripheralBus(new ActorDirectory(), txClock);
        var txNic = new NicEdgeActor(txBus.Directory.AllocatePeripheralActorId(), txAddr, txBus.Buffers, txClock, txBackend, edgeTileId: 0, maxCredits: 512);
        var txDesc = txBus.AttachPeripheral(txNic);
        Assert.True(CapabilityToken.TryReadFrom(txBus.Send(txBus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: txDesc.DeviceId).PayloadBytes.Span, out var txCap));

        var rxClock = new ClockEdgeActor();
        var rxBus = new PeripheralBus(new ActorDirectory(), rxClock);
        var rxNic = new NicEdgeActor(rxBus.Directory.AllocatePeripheralActorId(), rxAddr, rxBus.Buffers, rxClock, rxBackend, edgeTileId: 1, maxCredits: 512);
        var rxDesc = rxBus.AttachPeripheral(rxNic);
        Assert.True(CapabilityToken.TryReadFrom(rxBus.Send(rxBus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: rxDesc.DeviceId).PayloadBytes.Span, out var rxCap));

        var txUnderlay = new NicFlipUnderlay(txBus, txCap, sinkActorId: 77_001, rxPoolSize: 16, initialTxPoolSize: 4);
        var rxUnderlay = new NicFlipUnderlay(rxBus, rxCap, sinkActorId: 77_002, rxPoolSize: 16, initialTxPoolSize: 4);

        var received = 0;
        var firstFrameArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rxUnderlay.DatagramReceived += (_, _) =>
        {
            if (Interlocked.Increment(ref received) >= 4)
            {
                firstFrameArrived.TrySetResult();
            }
        };

        using var cts = new CancellationTokenSource(TestTimeout);
        var payload = new byte[256];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        // Blast continuous UDP loopback traffic from two tasks while concurrently disposing both underlays.
        var senderTask = Task.Run(() =>
        {
            var i = 0;
            while (!cts.IsCancellationRequested && i < 300)
            {
                try
                {
                    txUnderlay.Send(rxUnderlay.LocalEndpoint, payload);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                i++;
            }
        });

        var replyTask = Task.Run(() =>
        {
            var i = 0;
            while (!cts.IsCancellationRequested && i < 150)
            {
                try
                {
                    rxUnderlay.Send(txUnderlay.LocalEndpoint, payload);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                i++;
            }
        });

        await firstFrameArrived.Task.WaitAsync(TestTimeout).ConfigureAwait(true);

        // Dispose both underlays concurrently while UDP ReceiveLoopAsync and TX tasks are active!
        rxUnderlay.Dispose();
        txUnderlay.Dispose();
        await cts.CancelAsync().ConfigureAwait(true);
        await Task.WhenAll(senderTask, replyTask).WaitAsync(TestTimeout).ConfigureAwait(true);

        // Wait briefly for any in-flight UdpEncapBackend ReceiveLoopAsync callback to exit cleanly.
        txBackend.Dispose();
        rxBackend.Dispose();

        // Both NICs MUST be unsubscribed with ZERO leaked BufferCaps purely from NicFlipUnderlay.Dispose()!
        Assert.False(rxNic.Subscription.IsSubscribed);
        Assert.False(txNic.Subscription.IsSubscribed);
        Assert.Equal(0, rxNic.RxPoolDepth);
        Assert.Equal(0, txNic.RxPoolDepth);
        Assert.Equal(0UL, rxBus.Buffers.GetDeviceAllocatedBytes(rxNic.ActorId));
        Assert.Equal(0UL, txBus.Buffers.GetDeviceAllocatedBytes(txNic.ActorId));
    }
}
