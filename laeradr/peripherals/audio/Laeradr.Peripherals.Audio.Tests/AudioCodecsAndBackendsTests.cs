using System.Buffers.Binary;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Peripherals.Audio.Tests;

public sealed class AudioCodecsAndBackendsTests
{
    [Fact]
    public void WireCodecs_RoundTrip_ExactSizes_And_RejectTruncatedPayloads()
    {
        // DspInfo (30 B)
        var dspInfo = new DspInfo(
            48_000,
            128,
            64,
            16,
            16,
            16,
            32,
            256,
            16,
            0x0007,
            AudioDspFeatureFlags.SupportsCapture | AudioDspFeatureFlags.SupportsSpatial3D | AudioDspFeatureFlags.VirtualBackend,
            944);
        var dspBytes = dspInfo.Encode();
        Assert.Equal(DspInfo.ByteSize, dspBytes.Length);
        Assert.True(DspInfo.TryDecode(dspBytes, out var decodedInfo));
        Assert.Equal(dspInfo, decodedInfo);
        Assert.False(DspInfo.TryDecode(dspBytes.AsSpan(0, 10), out _));
        Assert.Throws<ArgumentException>(() => dspInfo.WriteTo(new byte[4]));

        // AudioEndpointDescriptor (52 B) & List
        var ep = new AudioEndpointDescriptor(
            1,
            AudioEndpointDirection.Output,
            true,
            2,
            SampleFormat.Float32Planar,
            AudioDspConstants.AllSupportedRatesMask,
            128,
            0x1234,
            "VirtualDAC0");
        var epBytes = ep.Encode();
        Assert.Equal(AudioEndpointDescriptor.ByteSize, epBytes.Length);
        Assert.True(AudioEndpointDescriptor.TryDecode(epBytes, out var decodedEp));
        Assert.Equal(ep, decodedEp);
        Assert.False(AudioEndpointDescriptor.TryDecode(epBytes.AsSpan(0, 10), out _));
        Assert.Throws<ArgumentException>(() => ep.WriteTo(new byte[4]));

        var listBytes = AudioEndpointDescriptor.EncodeList([ep]);
        Assert.True(AudioEndpointDescriptor.TryDecodeList(listBytes, out var decodedList));
        Assert.Single(decodedList);
        Assert.Equal(ep, decodedList[0]);
        Assert.False(AudioEndpointDescriptor.TryDecodeList([], out _));
        Assert.False(AudioEndpointDescriptor.TryDecodeList(listBytes.AsSpan(0, 8), out _));

        // DspConfig, AllocAudioBufferRequest, CreateNodeRequest, AudioNodeInfo
        var cfg = new DspConfig(96_000, 256, 900);
        Assert.True(DspConfig.TryDecode(cfg.Encode(), out var decodedCfg));
        Assert.Equal(cfg, decodedCfg);
        Assert.False(DspConfig.TryDecode(new byte[2], out _));

        var alloc = new AllocAudioBufferRequest(128, 2, SampleFormat.Pcm24In32Interleaved);
        Assert.True(AllocAudioBufferRequest.TryDecode(alloc.Encode(), out var decodedAlloc));
        Assert.Equal(alloc, decodedAlloc);
        Assert.False(AllocAudioBufferRequest.TryDecode(new byte[2], out _));

        var create = new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, 5, TapPoint.PostLimiter, 8, AudioNodeFlags.MeteringOnly);
        Assert.True(CreateNodeRequest.TryDecode(create.Encode(), out var decodedCreate));
        Assert.Equal(create, decodedCreate);
        Assert.False(CreateNodeRequest.TryDecode(new byte[2], out _));

        var nodeInfo = new AudioNodeInfo(7, 2, 8);
        Assert.True(AudioNodeInfo.TryDecode(nodeInfo.Encode(), out var decodedNodeInfo));
        Assert.Equal(nodeInfo, decodedNodeInfo);
        Assert.False(AudioNodeInfo.TryDecode(new byte[2], out _));

        // SetRoute, RouteInfo, RemoveRoute, Spatial, Listener
        var setRoute = new SetRouteRequest(1, 2, 0.75f, -0.25f, 64, SpatialMode.Spatial3D, true);
        var setRouteBytes = setRoute.Encode();
        Assert.True(SetRouteRequest.TryDecode(setRouteBytes, out var decodedRoute));
        Assert.Equal(setRoute, decodedRoute);
        Assert.False(SetRouteRequest.TryDecode(new byte[4], out _));
        setRouteBytes[19] = 2; // invalid muted flag
        Assert.False(SetRouteRequest.TryDecode(setRouteBytes, out _));

        var routeInfo = new RouteInfo(9, 3);
        Assert.True(RouteInfo.TryDecode(routeInfo.Encode(), out var decodedRouteInfo));
        Assert.Equal(routeInfo, decodedRouteInfo);
        Assert.False(RouteInfo.TryDecode(new byte[2], out _));

        var removeRoute = new RemoveRouteRequest(1, 2, 32);
        Assert.True(RemoveRouteRequest.TryDecode(removeRoute.Encode(), out var decodedRemove));
        Assert.Equal(removeRoute, decodedRemove);
        Assert.False(RemoveRouteRequest.TryDecode(new byte[2], out _));

        var spatial = new SetSpatialSourceRequest(1, 2, 3f, 4f, -5f, 1f, 50f, 1.5f, DistanceModel.LinearClamped, 0);
        Assert.True(SetSpatialSourceRequest.TryDecode(spatial.Encode(), out var decodedSpatial));
        Assert.Equal(spatial, decodedSpatial);
        Assert.False(SetSpatialSourceRequest.TryDecode(new byte[4], out _));

        var listener = SetListenerPoseRequest.Default;
        Assert.True(SetListenerPoseRequest.TryDecode(listener.Encode(), out var decodedListener));
        Assert.Equal(listener, decodedListener);
        Assert.False(SetListenerPoseRequest.TryDecode(new byte[4], out _));

        // BiquadCoefficients, CompressorParams, SetBusFxRequest
        var bq = new BiquadCoefficients(0.5f, 0.25f, 0.1f, -0.3f, 0.2f);
        Assert.Throws<ArgumentException>(() => bq.WriteTo(new byte[4]));
        Assert.Throws<ArgumentException>(() => BiquadCoefficients.ReadFrom(new byte[4]));
        var comp = CompressorParams.Default;
        Assert.Throws<ArgumentException>(() => comp.WriteTo(new byte[4]));
        Assert.Throws<ArgumentException>(() => CompressorParams.ReadFrom(new byte[4]));

        var fx = new SetBusFxRequest(3, [bq, BiquadCoefficients.Identity], CompressorEnabled: true, comp);
        var fxBytes = fx.Encode();
        Assert.True(SetBusFxRequest.TryDecode(fxBytes, out var decodedFx));
        Assert.NotNull(decodedFx);
        Assert.Equal(3U, decodedFx!.NodeId);
        Assert.Equal(2, decodedFx.Biquads.Count);
        Assert.Equal(bq, decodedFx.Biquads[0]);
        Assert.True(decodedFx.CompressorEnabled);
        Assert.Equal(comp, decodedFx.Compressor);
        Assert.False(SetBusFxRequest.TryDecode(new byte[2], out _));
        fxBytes[5] = 2; // invalid comp flag
        Assert.False(SetBusFxRequest.TryDecode(fxBytes, out _));
        Assert.False(SetBusFxRequest.TryDecode(fx.Encode().AsSpan(0, 12), out _));

        // AudioBufferSubmission & AudioBufferResult
        var bufCap = new BufferCap(10, 1, 1024, 64, CapPermissions.Read | CapPermissions.Write, 2);
        var sub = new AudioBufferSubmission(bufCap, 4, 128, 2, SampleFormat.Float32Planar, 0);
        Assert.True(AudioBufferSubmission.TryDecode(sub.Encode(), out var decodedSub));
        Assert.Equal(sub, decodedSub);
        Assert.False(AudioBufferSubmission.TryDecode(new byte[8], out _));

        var res = new AudioBufferResult(bufCap, 4, 99, 1234, 128, 2, AudioBufferStatusFlags.Overrun | AudioBufferStatusFlags.LimiterEngaged);
        Assert.Equal(64, AudioBufferResult.ByteSize);
        Assert.True(AudioBufferResult.TryDecode(res.Encode(), out var decodedRes));
        Assert.Equal(res, decodedRes);
        Assert.False(AudioBufferResult.TryDecode(new byte[8], out _));

        // ConfigureMeteringRequest & DspStats
        var meterCfg = new ConfigureMeteringRequest(4, 2, true);
        var meterCfgBytes = meterCfg.Encode();
        Assert.True(ConfigureMeteringRequest.TryDecode(meterCfgBytes, out var decodedMeterCfg));
        Assert.Equal(meterCfg, decodedMeterCfg);
        Assert.False(ConfigureMeteringRequest.TryDecode(new byte[2], out _));
        meterCfgBytes[6] = 2;
        Assert.False(ConfigureMeteringRequest.TryDecode(meterCfgBytes, out _));

        var stats = new DspStats(10, 1280, 1, 2, 3, 4, 5, 6);
        Assert.True(DspStats.TryDecode(stats.Encode(), out var decodedStats));
        Assert.Equal(stats, decodedStats);
        Assert.False(DspStats.TryDecode(new byte[8], out _));

        // Events: QuantumTick (32 B), AudioMeterEvent (56 B), EndpointConnected (64 B), EndpointDisconnected (24 B), XRunTelemetry (32 B)
        var qTick = new QuantumTickEvent(11, 1408, 500, 3, 7);
        Assert.Equal(32, QuantumTickEvent.ByteSize);
        Assert.True(QuantumTickEvent.TryDecode(qTick.Encode(), out var decodedTick));
        Assert.Equal(qTick, decodedTick);
        Assert.False(QuantumTickEvent.TryDecode(new byte[4], out _));
        Assert.Throws<ArgumentException>(() => qTick.WriteTo(new byte[4]));

        var bands = default(SpectrumBands16);
        for (var i = 0; i < 16; i++)
        {
            bands[i] = (byte)(i * 15);
        }

        var meterEvt = new AudioMeterEvent(12, 600, 4, 9, 10_000, 8_500, 7_071, 6_000, AudioMeterFlags.PeakLeftClip | AudioMeterFlags.SpectrumValid, 2, bands);
        var meterBytes = meterEvt.Encode();
        Assert.Equal(56, meterBytes.Length);
        Assert.True(AudioMeterEvent.TryDecode(meterBytes, out var decodedMeter));
        Assert.Equal(meterEvt, decodedMeter);
        Assert.True(meterEvt == decodedMeter);
        Assert.False(meterEvt != decodedMeter);
        Assert.Equal(meterEvt.GetHashCode(), decodedMeter.GetHashCode());
        Assert.True(meterEvt.Equals((object)decodedMeter));
        Assert.False(meterEvt.Equals("not-a-meter"));
        Assert.False(AudioMeterEvent.TryDecode(new byte[10], out _));
        Assert.Throws<ArgumentException>(() => meterEvt.WriteTo(new byte[4]));

        // When SpectrumValid is unset, bytes 36..52 must be zeroed on wire
        var noSpecEvt = new AudioMeterEvent(12, 600, 4, 0, 5000, 5000, 3000, 3000, AudioMeterFlags.None, 2, bands);
        var noSpecBytes = noSpecEvt.Encode();
        for (var i = 36; i < 52; i++)
        {
            Assert.Equal(0, noSpecBytes[i]);
        }

        var epConn = new EndpointConnectedEvent(700, ep);
        Assert.Equal(64, EndpointConnectedEvent.ByteSize);
        Assert.True(EndpointConnectedEvent.TryDecode(epConn.Encode(), out var decodedEpConn));
        Assert.Equal(epConn, decodedEpConn);
        Assert.False(EndpointConnectedEvent.TryDecode(new byte[8], out _));

        var epDisc = new EndpointDisconnectedEvent(701, 1, 0x0002, 3);
        Assert.Equal(24, EndpointDisconnectedEvent.ByteSize);
        Assert.True(EndpointDisconnectedEvent.TryDecode(epDisc.Encode(), out var decodedEpDisc));
        Assert.Equal(epDisc, decodedEpDisc);
        Assert.False(EndpointDisconnectedEvent.TryDecode(new byte[4], out _));

        var xrun = new XRunTelemetryEvent(13, 800, 4, XRunKind.SanitizedNaN, 42);
        Assert.Equal(32, XRunTelemetryEvent.ByteSize);
        Assert.True(XRunTelemetryEvent.TryDecode(xrun.Encode(), out var decodedXrun));
        Assert.Equal(xrun, decodedXrun);
        Assert.False(XRunTelemetryEvent.TryDecode(new byte[4], out _));
    }

    [Fact]
    public void SampleConverter_StrideMath_FormatConversions_And_Sanitization()
    {
        // Default 128 frames planar f32: 128 * 4 = 512 B (exact 8x64B, zero padding)
        Assert.True(AudioSampleConverter.TryComputeBufferLayout(128, 2, SampleFormat.Float32Planar, out var stride, out var req));
        Assert.Equal(512UL, stride);
        Assert.Equal(1024UL, req);

        // Non-multiple of 16 frames rounds channel stride up to 64B
        Assert.True(AudioSampleConverter.TryComputeBufferLayout(17, 2, SampleFormat.Float32Planar, out stride, out req));
        Assert.Equal(128UL, stride);
        Assert.Equal(256UL, req);

        // PCM16 & PCM24 interleaved layout
        Assert.True(AudioSampleConverter.TryComputeBufferLayout(128, 2, SampleFormat.Pcm16Interleaved, out _, out req));
        Assert.Equal(512UL, req);
        Assert.True(AudioSampleConverter.TryComputeBufferLayout(128, 2, SampleFormat.Pcm24In32Interleaved, out _, out req));
        Assert.Equal(1024UL, req);

        // Invalid / overflow layout rejections
        Assert.False(AudioSampleConverter.TryComputeBufferLayout(0, 2, SampleFormat.Float32Planar, out _, out _));
        Assert.False(AudioSampleConverter.TryComputeBufferLayout(128, 0, SampleFormat.Float32Planar, out _, out _));
        Assert.False(AudioSampleConverter.TryComputeBufferLayout(128, 9, SampleFormat.Float32Planar, out _, out _));
        Assert.False(AudioSampleConverter.TryComputeBufferLayout(128, 2, (SampleFormat)0x9999, out _, out _));
        Assert.False(AudioSampleConverter.TryComputeBufferLayout(uint.MaxValue, 8, SampleFormat.Float32Planar, out _, out _));

        // Round-trip Float32Planar with NaN, +Inf, -Inf, and subnormal sanitization
        var srcPlanar = new[] { new float[64], new float[64] };
        var dstPlanar = new[] { new float[64], new float[64] };
        for (var i = 0; i < 64; i++)
        {
            srcPlanar[0][i] = (i - 32) / 32.0f;
            srcPlanar[1][i] = MathF.Sin(i * 0.2f) * 0.5f;
        }

        var f32Buf = new byte[512];
        AudioSampleConverter.WritePlanarToBuffer(srcPlanar, 2, 64, f32Buf, SampleFormat.Float32Planar, 0, 64);
        // Inject NaN, +Inf, -Inf, subnormal
        BinaryPrimitives.WriteSingleLittleEndian(f32Buf.AsSpan(0, 4), float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(f32Buf.AsSpan(4, 4), float.PositiveInfinity);
        BinaryPrimitives.WriteSingleLittleEndian(f32Buf.AsSpan(8, 4), float.NegativeInfinity);
        BinaryPrimitives.WriteSingleLittleEndian(f32Buf.AsSpan(12, 4), 1e-40f);

        AudioSampleConverter.ReadPlanarFromBuffer(f32Buf, SampleFormat.Float32Planar, 2, 64, 0, 64, dstPlanar, sanitize: true, out var sanitized);
        Assert.Equal(3UL, sanitized);
        Assert.Equal(0.0f, dstPlanar[0][0]);
        Assert.Equal(0.0f, dstPlanar[0][1]);
        Assert.Equal(0.0f, dstPlanar[0][2]);
        Assert.Equal(0.0f, dstPlanar[0][3]); // subnormal flushed to 0 without counting as NaN
        Assert.Equal(srcPlanar[0][4], dstPlanar[0][4], precision: 5);

        // Round-trip PCM16 interleaved
        var pcm16Buf = new byte[256];
        AudioSampleConverter.WritePlanarToBuffer(srcPlanar, 2, 64, pcm16Buf, SampleFormat.Pcm16Interleaved, 0, 64);
        AudioSampleConverter.ReadPlanarFromBuffer(pcm16Buf, SampleFormat.Pcm16Interleaved, 2, 64, 0, 64, dstPlanar, sanitize: false, out _);
        for (var i = 0; i < 64; i++)
        {
            Assert.InRange(MathF.Abs(dstPlanar[0][i] - Math.Clamp(srcPlanar[0][i], -1f, 1f)), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(dstPlanar[1][i] - Math.Clamp(srcPlanar[1][i], -1f, 1f)), 0f, 1e-3f);
        }

        // Round-trip PCM24-in-32 interleaved (verify low 8 bits zeroed!)
        var pcm24Buf = new byte[512];
        AudioSampleConverter.WritePlanarToBuffer(srcPlanar, 2, 64, pcm24Buf, SampleFormat.Pcm24In32Interleaved, 0, 64);
        for (var i = 0; i < 128; i++)
        {
            var raw = BinaryPrimitives.ReadInt32LittleEndian(pcm24Buf.AsSpan(i * 4, 4));
            Assert.Equal(0, raw & 0xFF);
        }

        AudioSampleConverter.ReadPlanarFromBuffer(pcm24Buf, SampleFormat.Pcm24In32Interleaved, 2, 64, 0, 64, dstPlanar, sanitize: false, out _);
        for (var i = 0; i < 64; i++)
        {
            Assert.InRange(MathF.Abs(dstPlanar[0][i] - Math.Clamp(srcPlanar[0][i], -1f, 1f)), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(dstPlanar[1][i] - Math.Clamp(srcPlanar[1][i], -1f, 1f)), 0f, 1e-5f);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AudioSampleConverter.ReadPlanarFromBuffer(f32Buf, (SampleFormat)99, 2, 64, 0, 64, dstPlanar, true, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AudioSampleConverter.WritePlanarToBuffer(srcPlanar, 2, 64, f32Buf, (SampleFormat)99, 0, 64));
    }

    [Fact]
    public void VirtualAudioClockBackend_AllCaptureModes_Loopback_And_WavExport()
    {
        var backend = new VirtualAudioClockBackend();
        Assert.True(backend.IsVirtualBackend);
        Assert.Equal(3, backend.GetEndpoints().Count);
        Assert.True(backend.TryGetEndpoint(VirtualAudioClockBackend.DefaultOutputEndpointId, out _));
        Assert.False(backend.TryGetEndpoint(999, out _));
        Assert.False(backend.SetEndpointConnected(999, false, out _));

        var dst = new[] { new float[128], new float[128] };

        // Sine mode
        backend.ConfigureCaptureGenerator(VirtualAudioClockBackend.DefaultInputEndpointId, new CaptureGeneratorConfig
        {
            Mode = CaptureGeneratorMode.Sine,
            FrequencyHz = 1000f,
            Amplitude = 0.5f,
        });
        backend.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, dst, 2, 128, 48_000, 1);
        Assert.True(dst[0].Max(MathF.Abs) > 0.45f);

        // Chirp mode
        backend.ConfigureCaptureGenerator(VirtualAudioClockBackend.DefaultInputEndpointId, new CaptureGeneratorConfig
        {
            Mode = CaptureGeneratorMode.Chirp,
            FrequencyHz = 200f,
            EndFrequencyHz = 2000f,
            ChirpDurationFrames = 256,
            Amplitude = 0.6f,
        });
        backend.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, dst, 2, 128, 48_000, 2);
        Assert.True(dst[0].Max(MathF.Abs) > 0.4f);

        // Deterministic PRNG noise mode
        backend.ConfigureCaptureGenerator(VirtualAudioClockBackend.DefaultInputEndpointId, new CaptureGeneratorConfig
        {
            Mode = CaptureGeneratorMode.PrngNoise,
            Amplitude = 0.25f,
            PrngSeed = 12345UL,
        });
        var noiseA = new[] { new float[128], new float[128] };
        backend.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, noiseA, 2, 128, 48_000, 3);
        backend.ConfigureCaptureGenerator(VirtualAudioClockBackend.DefaultInputEndpointId, new CaptureGeneratorConfig
        {
            Mode = CaptureGeneratorMode.PrngNoise,
            Amplitude = 0.25f,
            PrngSeed = 12345UL,
        });
        var noiseB = new[] { new float[128], new float[128] };
        backend.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, noiseB, 2, 128, 48_000, 3);
        Assert.Equal(noiseA[0], noiseB[0]);
        Assert.True(noiseA[0].Max(MathF.Abs) > 0.05f);

        // Preloaded buffer (non-looping then silence)
        var preload = new[] { new[] { 0.1f, 0.2f, 0.3f, 0.4f }, new[] { -0.1f, -0.2f, -0.3f, -0.4f } };
        backend.SetPreloadedCaptureBuffer(VirtualAudioClockBackend.DefaultInputEndpointId, preload, 4, loop: false);
        backend.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, dst, 2, 8, 48_000, 4);
        Assert.Equal(0.1f, dst[0][0]);
        Assert.Equal(-0.4f, dst[1][3]);
        Assert.Equal(0.0f, dst[0][4]);

        // Preloaded buffer (looping)
        backend.SetPreloadedCaptureBuffer(VirtualAudioClockBackend.DefaultInputEndpointId, preload, 4, loop: true);
        backend.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, dst, 2, 8, 48_000, 5);
        Assert.Equal(0.1f, dst[0][4]);

        // Output consumption + Loopback + WAV recording/export
        backend.SetOutputRecording(VirtualAudioClockBackend.DefaultOutputEndpointId, true);
        var outAudio = new[] { new float[128], new float[128] };
        for (var i = 0; i < 128; i++)
        {
            outAudio[0][i] = 0.5f;
            outAudio[1][i] = -0.25f;
        }

        backend.ConsumeOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, outAudio, 2, 128, 48_000, 1);
        Assert.True(backend.TryCopyLastOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, dst, out var chOut, out var frOut));
        Assert.Equal(2, chOut);
        Assert.Equal(128, frOut);
        Assert.Equal(0.5f, dst[0][0]);
        Assert.Equal(-0.25f, dst[1][0]);

        var loopDst = new[] { new float[128], new float[128] };
        backend.FillCaptureQuantum(VirtualAudioClockBackend.DefaultLoopbackEndpointId, loopDst, 2, 128, 48_000, 2);
        Assert.Equal(0.5f, loopDst[0][0]);
        Assert.Equal(-0.25f, loopDst[1][0]);

        var wav = backend.ExportRecordedWav16(VirtualAudioClockBackend.DefaultOutputEndpointId, 48_000);
        Assert.Equal(44 + (128 * 2 * 2), wav.Length);
        Assert.Equal((byte)'R', wav[0]);
        Assert.Equal((byte)'W', wav[8]);
        Assert.Equal((byte)'d', wav[36]);

        // Disconnected endpoint produces silence
        Assert.True(backend.SetEndpointConnected(VirtualAudioClockBackend.DefaultInputEndpointId, false, out _));
        backend.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, dst, 2, 128, 48_000, 6);
        Assert.All(dst[0], static s => Assert.Equal(0.0f, s));

        // Unknown endpoint guards
        Assert.Throws<ArgumentException>(() => backend.ConfigureCaptureGenerator(999, new CaptureGeneratorConfig()));
        Assert.Throws<ArgumentException>(() => backend.SetPreloadedCaptureBuffer(999, preload, 4));
        Assert.Throws<ArgumentException>(() => backend.SetOutputRecording(999, true));
    }

    [Fact]
    public void HostAudioBridgeBackend_DisabledHeadless_And_EnabledLockFreeRings()
    {
        var inner = new VirtualAudioClockBackend();
        inner.ConfigureCaptureGenerator(VirtualAudioClockBackend.DefaultInputEndpointId, new CaptureGeneratorConfig
        {
            Mode = CaptureGeneratorMode.Sine,
            FrequencyHz = 440f,
            Amplitude = 0.5f,
        });

        Assert.Throws<ArgumentOutOfRangeException>(() => new HostAudioBridgeBackend(inner, ringCapacitySamplesPowerOfTwo: 300));
        var bridge = new HostAudioBridgeBackend(inner, ringCapacitySamplesPowerOfTwo: 512);
        Assert.True(bridge.IsVirtualBackend);
        Assert.False(bridge.IsLiveHostBridgeEnabled);
        Assert.Equal(512, bridge.RingCapacitySamples);

        var outPlanar = new[] { new float[64], new float[64] };
        var capPlanar = new[] { new float[64], new float[64] };
        Array.Fill(outPlanar[0], 0.4f);
        Array.Fill(outPlanar[1], -0.4f);

        // Disabled mode delegates directly without touching rings
        bridge.ConsumeOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, outPlanar, 2, 64, 48_000, 1);
        Assert.Equal(0, bridge.AvailableOutputSamples);
        bridge.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, capPlanar, 2, 64, 48_000, 1);
        Assert.True(capPlanar[0].Max(MathF.Abs) > 0.4f);

        // Enabled mode transfers through lock-free SPSC rings
        bridge.IsLiveHostBridgeEnabled = true;
        Assert.False(bridge.IsVirtualBackend);
        bridge.ConsumeOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, outPlanar, 2, 64, 48_000, 2);
        Assert.Equal(128, bridge.AvailableOutputSamples);

        var hostOut = new float[128];
        var read = bridge.ReadHostOutputInterleaved(hostOut);
        Assert.Equal(128, read);
        Assert.Equal(0.4f, hostOut[0]);
        Assert.Equal(-0.4f, hostOut[1]);

        // Overflow drops counted when host doesn't drain
        for (var i = 0; i < 6; i++)
        {
            bridge.ConsumeOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, outPlanar, 2, 64, 48_000, (ulong)(3 + i));
        }

        Assert.True(bridge.OutputOverflowDrops > 0);

        // Capture ring: underflow falls back cleanly, then populated host capture flows into planar
        bridge.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, capPlanar, 2, 64, 48_000, 3);
        Assert.Equal(1L, bridge.CaptureUnderflows);

        var hostMic = new float[128];
        for (var i = 0; i < 64; i++)
        {
            hostMic[i * 2] = 0.33f;
            hostMic[(i * 2) + 1] = -0.22f;
        }

        Assert.Equal(128, bridge.WriteHostCaptureInterleaved(hostMic));
        Assert.Equal(128, bridge.AvailableCaptureSamples);
        bridge.FillCaptureQuantum(VirtualAudioClockBackend.DefaultInputEndpointId, capPlanar, 2, 64, 48_000, 4);
        Assert.Equal(0.33f, capPlanar[0][0]);
        Assert.Equal(-0.22f, capPlanar[1][0]);

        bridge.ResetRings();
        Assert.Equal(0, bridge.AvailableOutputSamples);
        Assert.Equal(0, bridge.AvailableCaptureSamples);
    }
}
