using Hermjoll.Benchmarks.Harness;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;

namespace Laeradr.Peripherals.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new DisplayPresentBenchmark(),
            new InputImuStreamBenchmark(),
            new NicVirtualSwitchTxRxBenchmark(),
            new BusHotPlugDispatchBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x Laeradr peripheral scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static CapabilityToken AttachAndClaim(PeripheralBus bus, IPeripheralEdgeActor actor)
    {
        var desc = bus.AttachPeripheral(actor);
        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var cap);
        return cap;
    }

    private sealed class DisplayPresentBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            PeripheralBus Bus,
            DisplayEdgeActor Display,
            CapabilityToken DispCap,
            BufferCap FbCap,
            uint Stride,
            byte[] PresentPayload);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-periph-display-present",
            BaseSize: 256,
            WarmupIterations: 7,
            MeasuredIterations: 15);

        public object Prepare(int size)
        {
            var clock = new ClockEdgeActor();
            var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);
            var display = new DisplayEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, clock);
            var dispCap = AttachAndClaim(bus, display);

            bus.Send(dispCap, DisplayCommandIds.SetMode, payload: new SetModeRequest(256, 256, 60_000, PixelFormat.Rgba8888Srgb).Encode());
            var stride = DisplayMode.ComputeAlignedStride(256, PixelFormat.Rgba8888Srgb);
            var alloc = bus.Send(dispCap, DisplayCommandIds.AllocFramebuffer, payload: new AllocFramebufferRequest(256, 256, PixelFormat.Rgba8888Srgb).Encode());
            BufferCap.TryReadFrom(alloc.PayloadBytes.Span, out var fbCap);

            var dirty = new DirtyRect(32, 32, 64, 64);
            var presentPayload = new PresentBufferRequest(
                fbCap,
                256,
                256,
                stride,
                PixelFormat.Rgba8888Srgb,
                PresentMode.Mailbox,
                HasDirtyRect: true,
                dirty).Encode();

            return new BenchState(bus, display, dispCap, fbCap, stride, presentPayload);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var stride = (int)s.Stride;
            long presented = 0;

            for (var i = 0; i < size; i++)
            {
                if (s.Bus.Buffers.TryGetComputeSpan(s.FbCap, requireWrite: true, out var span, out _))
                {
                    var fill = (byte)(i & 0xFF);
                    for (var y = 32; y < 96; y++)
                    {
                        span.Slice((y * stride) + (32 * 4), 64 * 4).Fill(fill);
                    }
                }

                s.Bus.Send(s.DispCap, DisplayCommandIds.PresentBuffer, payload: s.PresentPayload);
                if (s.Display.TriggerVBlank())
                {
                    presented++;
                }
            }

            return presented + s.Display.FrontBufferSpan[(32 * stride) + (32 * 4)];
        }
    }

    private sealed class InputImuStreamBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-periph-input-imu-stream",
            BaseSize: 128,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size) => size;

        public long Run(int size, object? state)
        {
            var clock = new ClockEdgeActor();
            var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);
            long delivered = 0;
            var sinkCap = bus.RegisterSink(70_000, onEvent: _ => delivered++);

            var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, maxCredits: 4096);
            var ptr = new PointerEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, maxCredits: 4096);
            var imu = new ImuEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock, maxCredits: 4096);

            var kCap = AttachAndClaim(bus, kbd);
            var pCap = AttachAndClaim(bus, ptr);
            var iCap = AttachAndClaim(bus, imu);

            var sinkBytes = sinkCap.ToBytes();
            bus.Send(kCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 4096), sinkBytes);
            bus.Send(pCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 4096), sinkBytes);
            bus.Send(iCap, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 4096), sinkBytes);
            bus.Send(iCap, InputCommandIds.ConfigureImu, payload: new ImuConfig(200, 8, 1000).Encode());

            for (var i = 0; i < size; i++)
            {
                clock.Advance(5);
                kbd.InjectKeyEvent((ushort)(0x04 + (i & 0x0F)), (i & 1) == 0 ? KeyAction.Down : KeyAction.Up);
                ptr.InjectMotionRel(2, -1);
                imu.SetSensorState(0.1f, -0.2f, ImuEdgeActor.StandardGravityMps2, 0.05f, 0.02f, -0.01f);
                imu.TickSample();

                if ((i & 63) == 63)
                {
                    bus.DrainSinkEvents(70_000);
                    bus.Send(kCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(KeyboardStreamMask.KeyEvents, 256));
                    bus.Send(pCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(PointerStreamMask.All, 256));
                    bus.Send(iCap, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(ImuStreamMask.Samples, 256));
                }
            }

            bus.DrainSinkEvents(70_000);
            return delivered;
        }
    }

    private sealed class NicVirtualSwitchTxRxBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-periph-nic-vswitch-txrx",
            BaseSize: 128,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var payload = new byte[512];
            for (var i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(i & 0xFF);
            }

            return payload;
        }

        public long Run(int size, object? state)
        {
            var payload = (byte[])state!;
            var clock = new ClockEdgeActor();
            var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);
            var vswitch = new VirtualSwitchBackend();

            const ulong addrA = 0x0000_0000_0000_0001UL;
            const ulong addrB = 0x0000_0000_0000_0002UL;
            var nicA = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), addrA, bus.Buffers, clock, vswitch, edgeTileId: 0, maxCredits: 4096);
            var nicB = new NicEdgeActor(bus.Directory.AllocatePeripheralActorId(), addrB, bus.Buffers, clock, vswitch, edgeTileId: 1, maxCredits: 4096);

            var capA = AttachAndClaim(bus, nicA);
            var capB = AttachAndClaim(bus, nicB);

            long rxCount = 0;
            var sinkB = bus.RegisterSink(71_000, onEvent: evt =>
            {
                if (evt.EventTag == NicEventTag.RxBufferFrame)
                {
                    var rx = RxBufferFrameEvent.Decode(evt.Payload.Span);
                    bus.Send(capB, NicCommandIds.PostRxBuffer, payload: rx.Buffer.ToBytes());
                    rxCount++;
                }
            });

            bus.Send(capB, PeripheralCommandIds.Subscribe, PeripheralBus.PackSubscribeArg(NicStreamMask.RxFrames, 4096), sinkB.ToBytes());

            var txAlloc = bus.Send(capA, NicCommandIds.AllocPacketBuffer, argument: 1536);
            BufferCap.TryReadFrom(txAlloc.PayloadBytes.Span, out var txBuf);
            bus.Buffers.TryWriteComputeBytes(txBuf, 0, payload, out _);

            for (var r = 0; r < 4; r++)
            {
                var rxAlloc = bus.Send(capB, NicCommandIds.AllocPacketBuffer, argument: 1536);
                BufferCap.TryReadFrom(rxAlloc.PayloadBytes.Span, out var rxBuf);
                bus.Send(capB, NicCommandIds.PostRxBuffer, payload: rxBuf.ToBytes());
            }

            var txRequestBytes = new TransmitBufferRequest(
                txBuf,
                new TxMeta(addrB, NicProtocolTags.Flip, PayloadOffset: 0, (ushort)payload.Length)).Encode();

            for (var i = 0; i < size; i++)
            {
                bus.Send(capA, NicCommandIds.TransmitBuffer, payload: txRequestBytes);
                if ((i & 63) == 63)
                {
                    bus.DrainSinkEvents(71_000);
                    bus.Send(capB, PeripheralCommandIds.GrantCredits, PeripheralBus.PackSubscribeArg(NicStreamMask.RxFrames, 128));
                }
            }

            bus.DrainSinkEvents(71_000);
            return rxCount + (long)nicB.StatsSnapshot.RxBytes;
        }
    }

    private sealed class BusHotPlugDispatchBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-periph-bus-hotplug-dispatch",
            BaseSize: 64,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size) => size;

        public long Run(int size, object? state)
        {
            var clock = new ClockEdgeActor();
            var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);
            long checksum = 0;

            for (var i = 0; i < size; i++)
            {
                var kbd = new KeyboardEdgeActor(bus.Directory.AllocatePeripheralActorId(), clock);
                var desc = bus.AttachPeripheral(kbd);
                var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
                CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var cap);
                var info = bus.Send(cap, InputCommandIds.GetKeyboardInfo);
                checksum += (long)info.ScalarResult;
                bus.DetachPeripheral(desc.DeviceId);
            }

            return checksum + (long)bus.Directory.ManifestEpoch;
        }
    }
}
