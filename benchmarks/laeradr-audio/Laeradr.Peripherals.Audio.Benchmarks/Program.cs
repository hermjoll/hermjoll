using System.Buffers.Binary;
using Hermjoll.Benchmarks.Harness;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;

namespace Laeradr.Peripherals.Audio.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new MultiStreamMixBenchmark(),
            new Spatial3DMixBenchmark(),
            new BiquadFxLimiterBenchmark(),
            new TapAndMeteringPipelineBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x Laeradr Audio DSP scaling benchmarks exceeded their ceiling.");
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

    private static uint CreateNode(PeripheralBus bus, CapabilityToken cap, CreateNodeRequest req)
    {
        var resp = bus.Send(cap, AudioDspCommand.CreateNode, payload: req.Encode());
        AudioNodeInfo.TryDecode(resp.PayloadBytes.Span, out var info);
        return info.NodeId;
    }

    /// <summary>
    /// Scales active stereo streams (<c>8 -&gt; 64</c>) through 4 MixBuses into a shared OutputBus
    /// over 64 quanta, verifying O((V + E) * quantum_frames) work with 0 B hot-loop allocations.
    /// </summary>
    private sealed class MultiStreamMixBenchmark : IScalingBenchmark
    {
        private const int QuantaPerRun = 64;

        private sealed record BenchState(AudioDspEdgeActor Dsp, VirtualAudioClockBackend Backend, float[][] Scratch);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-audio-multistream-mix",
            BaseSize: 8,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var clock = new ClockEdgeActor();
            var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);
            var backend = new VirtualAudioClockBackend();
            backend.ConfigureCaptureGenerator(VirtualAudioClockBackend.DefaultInputEndpointId, new CaptureGeneratorConfig
            {
                Mode = CaptureGeneratorMode.Sine,
                FrequencyHz = 440f,
                Amplitude = 0.05f,
            });

            var dsp = new AudioDspEdgeActor(
                bus.Directory.AllocatePeripheralActorId(),
                bus.Buffers,
                clock,
                backend,
                maxCaptures: 128,
                maxMixBuses: 16,
                maxOutputs: 4,
                maxRoutes: 256);
            var cap = AttachAndClaim(bus, dsp);

            var outputId = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));
            var mixBuses = new uint[4];
            for (var m = 0; m < mixBuses.Length; m++)
            {
                mixBuses[m] = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
                bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixBuses[m], outputId, 0.5f, 0.0f, 0).Encode());
            }

            for (var s = 0; s < size; s++)
            {
                var srcId = CreateNode(bus, cap, new CreateNodeRequest(
                    AudioNodeKind.CaptureStream,
                    2,
                    SampleFormat.Float32Planar,
                    VirtualAudioClockBackend.DefaultInputEndpointId,
                    Flags: AudioNodeFlags.MeteringOnly));
                var dstBus = mixBuses[s & 3];
                var pan = ((s % 5) - 2) * 0.4f;
                bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(srcId, dstBus, 0.25f, pan, 0).Encode());
            }

            return new BenchState(dsp, backend, [new float[128], new float[128]]);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            ulong seq = 0;
            for (var q = 0; q < QuantaPerRun; q++)
            {
                seq = s.Dsp.ProcessQuantum();
            }

            s.Backend.TryCopyLastOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, s.Scratch, out _, out _);
            return (long)seq + BitConverter.SingleToInt32Bits(s.Scratch[0][0]);
        }
    }

    /// <summary>
    /// Scales 3D spatialized sound sources (<c>4 -&gt; 32</c>) with distance attenuation, ILD,
    /// contralateral head-shadow filtering, and fractional ITD delay lines with 0 B hot-loop allocations.
    /// </summary>
    private sealed class Spatial3DMixBenchmark : IScalingBenchmark
    {
        private const int QuantaPerRun = 64;

        private sealed record BenchState(AudioDspEdgeActor Dsp, VirtualAudioClockBackend Backend, float[][] Scratch);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-audio-spatial-3d-mix",
            BaseSize: 4,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var clock = new ClockEdgeActor();
            var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);
            var backend = new VirtualAudioClockBackend();
            backend.ConfigureCaptureGenerator(VirtualAudioClockBackend.DefaultInputEndpointId, new CaptureGeneratorConfig
            {
                Mode = CaptureGeneratorMode.Sine,
                FrequencyHz = 660f,
                Amplitude = 0.08f,
            });

            var dsp = new AudioDspEdgeActor(
                bus.Directory.AllocatePeripheralActorId(),
                bus.Buffers,
                clock,
                backend,
                maxCaptures: 64,
                maxOutputs: 4,
                maxRoutes: 128);
            var cap = AttachAndClaim(bus, dsp);

            var outputId = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));
            bus.Send(cap, AudioDspCommand.SetListenerPose, payload: SetListenerPoseRequest.Default.Encode());

            for (var i = 0; i < size; i++)
            {
                var srcId = CreateNode(bus, cap, new CreateNodeRequest(
                    AudioNodeKind.CaptureStream,
                    1,
                    SampleFormat.Float32Planar,
                    VirtualAudioClockBackend.DefaultInputEndpointId,
                    Flags: AudioNodeFlags.MeteringOnly));
                bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(
                    srcId,
                    outputId,
                    GainLinear: 0.3f,
                    Pan: 0.0f,
                    RampFrames: 0,
                    SpatialMode: SpatialMode.Spatial3D).Encode());

                var angle = i * (2.0f * MathF.PI / size);
                bus.Send(cap, AudioDspCommand.SetSpatialSource, payload: new SetSpatialSourceRequest(
                    srcId,
                    outputId,
                    X: MathF.Cos(angle) * 4.0f,
                    Y: 0.5f,
                    Z: MathF.Sin(angle) * 4.0f,
                    RefDistance: 1.0f,
                    MaxDistance: 50.0f,
                    RolloffFactor: 1.0f,
                    DistanceModel: DistanceModel.InverseClamped).Encode());
            }

            return new BenchState(dsp, backend, [new float[128], new float[128]]);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            ulong seq = 0;
            for (var q = 0; q < QuantaPerRun; q++)
            {
                seq = s.Dsp.ProcessQuantum();
            }

            s.Backend.TryCopyLastOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, s.Scratch, out _, out _);
            return (long)seq + BitConverter.SingleToInt32Bits(s.Scratch[0][0]) + BitConverter.SingleToInt32Bits(s.Scratch[1][0]);
        }
    }

    /// <summary>
    /// Scales quanta (<c>64 -&gt; 512</c>) through a 4-section BIBO-stable biquad EQ strip,
    /// feed-forward bus compressor, and mandatory OutputBus safety soft-limiter with 0 B allocations.
    /// </summary>
    private sealed class BiquadFxLimiterBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(AudioDspEdgeActor Dsp, VirtualAudioClockBackend Backend, float[][] Scratch);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-audio-biquad-fx-limiter",
            BaseSize: 64,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var clock = new ClockEdgeActor();
            var bus = new PeripheralBus(new ActorDirectory(), clock, enableReplayRecording: false);
            var backend = new VirtualAudioClockBackend();
            backend.ConfigureCaptureGenerator(VirtualAudioClockBackend.DefaultInputEndpointId, new CaptureGeneratorConfig
            {
                Mode = CaptureGeneratorMode.Chirp,
                FrequencyHz = 200f,
                EndFrequencyHz = 4000f,
                Amplitude = 0.85f,
            });

            var dsp = new AudioDspEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, clock, backend);
            var cap = AttachAndClaim(bus, dsp);

            var srcId = CreateNode(bus, cap, new CreateNodeRequest(
                AudioNodeKind.CaptureStream,
                2,
                SampleFormat.Float32Planar,
                VirtualAudioClockBackend.DefaultInputEndpointId,
                Flags: AudioNodeFlags.MeteringOnly));
            var mixId = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
            var outId = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));

            bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(srcId, mixId, 1.4f, 0.0f, 0).Encode());
            bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixId, outId, 1.2f, 0.0f, 0).Encode());

            BiquadCoefficients[] eq =
            [
                BiquadSection.CreateHighPass(80f, 0.707f, 48_000),
                BiquadSection.CreateLowPass(12_000f, 0.707f, 48_000),
                BiquadSection.CreateLowPass(8_000f, 0.8f, 48_000),
                BiquadSection.CreateHighPass(120f, 0.707f, 48_000),
            ];
            bus.Send(cap, AudioDspCommand.SetBusFx, payload: new SetBusFxRequest(
                mixId,
                eq,
                CompressorEnabled: true,
                new CompressorParams(-12f, 4f, 5f, 50f, 2f)).Encode());

            return new BenchState(dsp, backend, [new float[128], new float[128]]);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            ulong seq = 0;
            for (var q = 0; q < size; q++)
            {
                seq = s.Dsp.ProcessQuantum();
            }

            s.Backend.TryCopyLastOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, s.Scratch, out _, out _);
            return (long)seq + BitConverter.SingleToInt32Bits(s.Scratch[0][0]);
        }
    }

    /// <summary>
    /// Scales full end-to-end playback <see cref="BufferCap"/> submission, raw <c>PostTapBuffer</c>
    /// UI waveform capture, and 16-band Goertzel <see cref="AudioMeterEvent"/> delivery (<c>64 -&gt; 512</c> quanta).
    /// All setup runs in <see cref="Prepare"/> so <see cref="Run"/> measures strictly size-proportional work
    /// and allocations with zero LOH risk.
    /// </summary>
    private sealed class TapAndMeteringPipelineBenchmark : IScalingBenchmark
    {
        private sealed class BenchState
        {
            public BenchState(
                AudioDspEdgeActor dsp,
                EdgeIoRequest submitInReq,
                EdgeIoRequest submitTapReq,
                EdgeIoRequest grantReq)
            {
                Dsp = dsp;
                SubmitInReq = submitInReq;
                SubmitTapReq = submitTapReq;
                GrantReq = grantReq;
            }

            public AudioDspEdgeActor Dsp { get; }

            public EdgeIoRequest SubmitInReq { get; }

            public EdgeIoRequest SubmitTapReq { get; }

            public EdgeIoRequest GrantReq { get; }

            public long MeterEvents { get; set; }
        }

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "laeradr-audio-tap-and-metering",
            BaseSize: 64,
            WarmupIterations: 5,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var clock = new ClockEdgeActor();
            var buffers = new BufferCapTable();
            var backend = new VirtualAudioClockBackend();
            var dsp = new AudioDspEdgeActor(actorId: 10, buffers, clock, backend, maxCredits: 2048);

            var sinkCap = new CapabilityToken(80_000, 1, Laeradr.Simulator.Tile.CapPermissions.Send | Laeradr.Simulator.Tile.CapPermissions.Receive, IsCapabilityTagged: true);
            dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                0,
                65536,
                AudioDspCommand.Subscribe,
                PeripheralBus.PackSubscribeArg(AudioStreamMask.Metering, 2048),
                sinkCap.ToBytes()));

            var inResp = dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                1,
                65536,
                AudioDspCommand.CreateNode,
                0,
                new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar).Encode()));
            AudioNodeInfo.TryDecode(inResp.PayloadBytes.Span, out var inNode);

            var outResp = dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                2,
                65536,
                AudioDspCommand.CreateNode,
                0,
                new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar).Encode()));
            AudioNodeInfo.TryDecode(outResp.PayloadBytes.Span, out var outNode);

            var tapResp = dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                3,
                65536,
                AudioDspCommand.CreateNode,
                0,
                new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, outNode.NodeId, TapPoint.PostLimiter).Encode()));
            AudioNodeInfo.TryDecode(tapResp.PayloadBytes.Span, out var tapNode);

            dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                4,
                65536,
                AudioDspCommand.SetRoute,
                0,
                new SetRouteRequest(inNode.NodeId, outNode.NodeId, 0.8f, 0.0f, 0).Encode()));

            dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                5,
                65536,
                AudioDspCommand.ConfigureMetering,
                0,
                new ConfigureMeteringRequest(tapNode.NodeId, IntervalQuanta: 1, IncludeSpectrum: true).Encode()));

            var allocIn = dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                6,
                65536,
                AudioDspCommand.AllocAudioBuffer,
                0,
                new AllocAudioBufferRequest(128, 2, SampleFormat.Float32Planar).Encode()));
            BufferCap.TryReadFrom(allocIn.PayloadBytes.Span, out var inBuf);

            var allocTap = dsp.HandleMessage(new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                7,
                65536,
                AudioDspCommand.AllocAudioBuffer,
                0,
                new AllocAudioBufferRequest(128, 2, SampleFormat.Float32Planar).Encode()));
            BufferCap.TryReadFrom(allocTap.PayloadBytes.Span, out var tapBuf);

            if (buffers.TryGetComputeSpan(inBuf, requireWrite: true, out var inSpan, out _))
            {
                for (var f = 0; f < 128; f++)
                {
                    var sample = MathF.Sin(2.0f * MathF.PI * 1000.0f * f / 48_000.0f) * 0.5f;
                    BinaryPrimitives.WriteSingleLittleEndian(inSpan.Slice(f * 4, 4), sample);
                    BinaryPrimitives.WriteSingleLittleEndian(inSpan.Slice(512 + (f * 4), 4), sample);
                }
            }

            var submitInReq = new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                8,
                65536,
                AudioDspCommand.SubmitInputBuffer,
                0,
                new AudioBufferSubmission(inBuf, inNode.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());

            var submitTapReq = new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                9,
                65536,
                AudioDspCommand.PostTapBuffer,
                0,
                new AudioBufferSubmission(tapBuf, tapNode.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());

            var grantReq = new EdgeIoRequest(
                dsp.ActorId,
                dsp.EdgeTileId,
                10,
                65536,
                AudioDspCommand.GrantCredits,
                PeripheralBus.PackSubscribeArg(AudioStreamMask.Metering, 128),
                ReadOnlyMemory<byte>.Empty);

            var state = new BenchState(dsp, submitInReq, submitTapReq, grantReq);
            dsp.AttachEventDelivery((_, evt) =>
            {
                if (evt.EventTag == AudioEventTag.AudioMeterEvent)
                {
                    state.MeterEvents++;
                }

                return 0;
            });

            return state;
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            s.MeterEvents = 0;

            for (var q = 0; q < size; q++)
            {
                s.Dsp.HandleMessage(s.SubmitInReq);
                s.Dsp.HandleMessage(s.SubmitTapReq);
                s.Dsp.ProcessQuantum();

                if ((q & 63) == 63)
                {
                    s.Dsp.HandleMessage(s.GrantReq);
                }
            }

            return s.MeterEvents + (long)s.Dsp.QuantumSequence;
        }
    }
}
