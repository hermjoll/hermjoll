using System.Buffers.Binary;
using System.Collections.Immutable;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Laeradr.Workbench;
using Xunit;

namespace Laeradr.Peripherals.Audio.Tests;

public sealed class AudioDspProtocolAndNegativeControlsTests
{
    private static (PeripheralBus Bus, AudioDspEdgeActor Dsp, VirtualAudioClockBackend Backend, CapabilityToken AdminCap, DeviceDescriptor Descriptor) CreateHarness(
        AudioDspFeatureFlags? features = null,
        ulong maxBufferBytes = AudioDspConstants.DefaultMaxBufferBytes,
        ushort maxInputs = AudioDspConstants.DefaultMaxInputs,
        ushort maxRoutes = AudioDspConstants.DefaultMaxRoutes)
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var backend = new VirtualAudioClockBackend();
        var dsp = new AudioDspEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            clock,
            backend,
            edgeTileId: 0,
            name: "AudioDsp0",
            features: features ?? (AudioDspFeatureFlags.SupportsCapture
                | AudioDspFeatureFlags.SupportsSpatial3D
                | AudioDspFeatureFlags.SupportsBusFx
                | AudioDspFeatureFlags.SupportsPcmConversion
                | AudioDspFeatureFlags.SupportsInlineSpectrum
                | AudioDspFeatureFlags.SupportsHotplugEndpoints
                | AudioDspFeatureFlags.VirtualBackend),
            maxInputs: maxInputs,
            maxRoutes: maxRoutes,
            maxBufferBytes: maxBufferBytes);

        var desc = bus.AttachPeripheral(dsp);
        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(claim.Succeeded);
        Assert.True(CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var adminCap));
        return (bus, dsp, backend, adminCap, desc);
    }

    private static AudioNodeInfo CreateNode(PeripheralBus bus, CapabilityToken cap, CreateNodeRequest req)
    {
        var resp = bus.Send(cap, AudioDspCommand.CreateNode, payload: req.Encode());
        Assert.True(resp.Succeeded, $"CreateNode failed: 0x{resp.ErrorCode:X4}");
        Assert.True(AudioNodeInfo.TryDecode(resp.PayloadBytes.Span, out var info));
        return info;
    }

    private static BufferCap AllocBuffer(PeripheralBus bus, CapabilityToken cap, uint frames, ushort channels, SampleFormat format = SampleFormat.Float32Planar)
    {
        var resp = bus.Send(cap, AudioDspCommand.AllocAudioBuffer, payload: new AllocAudioBufferRequest(frames, channels, format).Encode());
        Assert.True(resp.Succeeded, $"AllocAudioBuffer failed: 0x{resp.ErrorCode:X4}");
        Assert.True(BufferCap.TryReadFrom(resp.PayloadBytes.Span, out var buf));
        return buf;
    }

    private static void WriteStereoSine(BufferCapTable buffers, BufferCap cap, int frames, float freqHz, float amplitude, uint sampleRateHz = 48_000)
    {
        Assert.True(buffers.TryGetComputeSpan(cap, requireWrite: true, out var span, out _));
        AudioSampleConverter.TryComputeBufferLayout((uint)frames, 2, SampleFormat.Float32Planar, out var stride, out _);
        var strideInt = (int)stride;
        for (var f = 0; f < frames; f++)
        {
            var s = MathF.Sin(2.0f * MathF.PI * freqHz * f / sampleRateHz) * amplitude;
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(f * 4, 4), s);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(strideInt + (f * 4), 4), s);
        }
    }

    // --- NORMATIVE NEGATIVE CONTROL #1 ---
    [Fact]
    public void NegativeControl1_CycleAndDepthOverflow_FailAtomicallyWithInvalidArgument()
    {
        var (bus, dsp, _, cap, _) = CreateHarness();

        var input = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var mixA = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        var mixB = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        var mixC = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        var mixD = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        var output = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));

        // Build chain of depth 4: input -> mixA -> mixB -> mixC -> output (length 4 edges, allowed)
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(input.NodeId, mixA.NodeId).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixA.NodeId, mixB.NodeId).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixB.NodeId, mixC.NodeId).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixC.NodeId, output.NodeId).Encode()).Succeeded);
        Assert.Equal(4U, dsp.StatsSnapshot.ActiveRoutes);

        // Attempt cycle: mixB -> mixA MUST fail with InvalidArgument without mutating active routes
        var cycleResp = bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixB.NodeId, mixA.NodeId).Encode());
        Assert.False(cycleResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, cycleResp.ErrorCode);
        Assert.Equal(4U, dsp.StatsSnapshot.ActiveRoutes);

        // Attempt depth > 4: mixC -> mixD -> output (depth 5 from input)
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixC.NodeId, mixD.NodeId).Encode()).Succeeded);
        Assert.Equal(5U, dsp.StatsSnapshot.ActiveRoutes);

        var depth5Resp = bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixD.NodeId, output.NodeId).Encode());
        Assert.False(depth5Resp.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, depth5Resp.ErrorCode);
        Assert.Equal(5U, dsp.StatsSnapshot.ActiveRoutes); // active routes unmutated!
    }

    // --- NORMATIVE NEGATIVE CONTROL #2 ---
    [Fact]
    public void NegativeControl2_UnstableBiquadPolesAndNaN_FailWithInvalidArgument()
    {
        var (bus, _, _, cap, _) = CreateHarness();
        var mixBus = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));

        // |a2| >= 1.0
        var r1 = bus.Send(cap, AudioDspCommand.SetBusFx, payload: new SetBusFxRequest(
            mixBus.NodeId, [new BiquadCoefficients(1f, 0f, 0f, 0f, 1.0f)]).Encode());
        Assert.False(r1.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, r1.ErrorCode);

        // |a1| >= 1.0 + a2
        var r2 = bus.Send(cap, AudioDspCommand.SetBusFx, payload: new SetBusFxRequest(
            mixBus.NodeId, [new BiquadCoefficients(1f, 0f, 0f, 1.5f, 0.5f)]).Encode());
        Assert.False(r2.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, r2.ErrorCode);

        // NaN coefficient
        var r3 = bus.Send(cap, AudioDspCommand.SetBusFx, payload: new SetBusFxRequest(
            mixBus.NodeId, [new BiquadCoefficients(float.NaN, 0f, 0f, 0f, 0f)]).Encode());
        Assert.False(r3.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, r3.ErrorCode);
    }

    // --- NORMATIVE NEGATIVE CONTROL #3 ---
    [Fact]
    public void NegativeControl3_UndersizedOrUnalignedBufferCap_FailsWithBufferFaultAndReturnsOwnership()
    {
        var (bus, _, _, cap, _) = CreateHarness();
        var input = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));

        // Allocate a 64-frame mono buffer (256 B), then submit claiming 128-frame stereo (needs 1024 B) -> BufferFault
        var undersized = AllocBuffer(bus, cap, 64, 1, SampleFormat.Float32Planar);
        var respUnder = bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(
            undersized, input.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());
        Assert.False(respUnder.Succeeded);
        Assert.Equal(HardwareErrorCodes.BufferFault, respUnder.ErrorCode);
        Assert.True(bus.Buffers.TryGetOwnership(undersized, out var ownershipAfterUnder));
        Assert.Equal(BufferOwnership.ComputeOwned, ownershipAfterUnder);

        // Non-64-byte-aligned BufferCap -> BufferFault, ownership untouched
        var validBuf = AllocBuffer(bus, cap, 128, 2, SampleFormat.Float32Planar);
        var unaligned = validBuf with { Alignment = 32 };
        var respAlign = bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(
            unaligned, input.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());
        Assert.False(respAlign.Succeeded);
        Assert.Equal(HardwareErrorCodes.BufferFault, respAlign.ErrorCode);
        Assert.True(bus.Buffers.TryGetOwnership(validBuf, out var ownershipAfterAlign));
        Assert.Equal(BufferOwnership.ComputeOwned, ownershipAfterAlign);
    }

    // --- NORMATIVE NEGATIVE CONTROL #4 ---
    [Fact]
    public void NegativeControl4_NaNAndInfinityOnStream0_SanitizedPreservingClean440HzSineOnSharedOutput()
    {
        var (bus, dsp, backend, cap, _) = CreateHarness();

        var stream0 = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var stream1 = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var output = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));

        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(stream0.NodeId, output.NodeId, 1.0f, 0.0f, 0).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(stream1.NodeId, output.NodeId, 1.0f, 0.0f, 0).Encode()).Succeeded);

        var poisonBuf = AllocBuffer(bus, cap, 128, 2);
        var cleanBuf = AllocBuffer(bus, cap, 128, 2);

        // Fill stream 0 with NaN and +Inf poison
        Assert.True(bus.Buffers.TryGetComputeSpan(poisonBuf, requireWrite: true, out var poisonSpan, out _));
        for (var ch = 0; ch < 2; ch++)
        {
            for (var f = 0; f < 128; f++)
            {
                var poisonVal = (f & 1) == 0 ? float.NaN : float.PositiveInfinity;
                BinaryPrimitives.WriteSingleLittleEndian(poisonSpan.Slice((ch * 512) + (f * 4), 4), poisonVal);
            }
        }

        // Fill stream 1 with clean 440 Hz sine (amplitude 0.5, well below 0.85 * 0.944 knee)
        WriteStereoSine(bus.Buffers, cleanBuf, 128, 440.0f, 0.5f);

        var sub0 = bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(poisonBuf, stream0.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());
        var sub1 = bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(cleanBuf, stream1.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());
        Assert.True(sub0.Succeeded);
        Assert.True(sub1.Succeeded);
        Assert.True(dsp.TryGetBufferPromise(sub0.ScalarResult, out var promise0));

        dsp.ProcessQuantum();

        Assert.Equal(256UL, dsp.StatsSnapshot.SanitizedSamples);
        Assert.True(promise0!.IsCompleted && promise0.Succeeded);
        Assert.True(promise0.Value.StatusFlags.HasFlag(AudioBufferStatusFlags.Sanitized));

        // Verify shared OutputBus carries the exact clean finite 440 Hz sine wave
        var rendered = new[] { new float[128], new float[128] };
        Assert.True(backend.TryCopyLastOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, rendered, out _, out _));
        for (var f = 0; f < 128; f++)
        {
            var expected = AudioSampleConverter.FlushSubnormal(MathF.Sin(2.0f * MathF.PI * 440.0f * f / 48_000.0f) * 0.5f);
            Assert.True(float.IsFinite(rendered[0][f]));
            Assert.True(float.IsFinite(rendered[1][f]));
            Assert.Equal(expected, rendered[0][f], precision: 5);
            Assert.Equal(expected, rendered[1][f], precision: 5);
        }
    }

    // --- NORMATIVE NEGATIVE CONTROL #5 ---
    [Fact]
    public void NegativeControl5_WriteOnlyCapCannotCallAdminCommands_FailsWithPermissionDenied()
    {
        var (bus, _, _, adminCap, _) = CreateHarness();
        var mixBus = CreateNode(bus, adminCap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        var output = CreateNode(bus, adminCap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));

        var writeOnly = adminCap.Attenuate(CapPermissions.Send | CapPermissions.Write);

        var rCfg = bus.Send(writeOnly, AudioDspCommand.ConfigureDsp, payload: new DspConfig(44_100, 128, 944).Encode());
        Assert.False(rCfg.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, rCfg.ErrorCode);

        var rCreate = bus.Send(writeOnly, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar).Encode());
        Assert.False(rCreate.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, rCreate.ErrorCode);

        var rRoute = bus.Send(writeOnly, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixBus.NodeId, output.NodeId).Encode());
        Assert.False(rRoute.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, rRoute.ErrorCode);

        var rFx = bus.Send(writeOnly, AudioDspCommand.SetBusFx, payload: new SetBusFxRequest(mixBus.NodeId, [BiquadCoefficients.Identity]).Encode());
        Assert.False(rFx.Succeeded);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, rFx.ErrorCode);
    }

    // --- NORMATIVE NEGATIVE CONTROL #6 ---
    [Fact]
    public void NegativeControl6_ZeroCreditMeteringCoalesces10IntervalsWithPreservedClipAndPeak()
    {
        var (bus, dsp, _, cap, _) = CreateHarness();

        var input = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var mixBus = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(input.NodeId, mixBus.NodeId, 1.0f, 0.0f, 0).Encode()).Succeeded);

        var sinkCap = bus.RegisterSink(75_000);
        // Subscribe to Metering with 0 initial credits
        var subResp = bus.Send(
            cap,
            AudioDspCommand.Subscribe,
            PeripheralBus.PackSubscribeArg(AudioStreamMask.Metering, 0),
            sinkCap.ToBytes());
        Assert.True(subResp.Succeeded);

        var meterCfgResp = bus.Send(
            cap,
            AudioDspCommand.ConfigureMetering,
            payload: new ConfigureMeteringRequest(mixBus.NodeId, IntervalQuanta: 1, IncludeSpectrum: true).Encode());
        Assert.True(meterCfgResp.Succeeded);

        var buf = AllocBuffer(bus, cap, 128, 2);

        // Run 10 metering intervals with 0 credits; inject a 0 dBFS (1.0f) clip on interval 3!
        for (var interval = 1; interval <= 10; interval++)
        {
            var amp = interval == 3 ? 1.0f : 0.1f;
            WriteStereoSine(bus.Buffers, buf, 128, 1000.0f, amp);
            if (interval == 3)
            {
                // Guarantee exact >= 1.0f peak sample
                Assert.True(bus.Buffers.TryGetComputeSpan(buf, requireWrite: true, out var span, out _));
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(0, 4), 1.0f);
            }

            Assert.True(bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(buf, input.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).Succeeded);
            dsp.ProcessQuantum();
        }

        // Zero events pushed while credits == 0
        Assert.Equal(0, bus.GetSinkEventCount(75_000));

        // GrantCredits(1) MUST push exactly 1 AudioMeterEvent with coalesced_quanta == 9 and preserved peak + clip flag
        var grantResp = bus.Send(cap, AudioDspCommand.GrantCredits, PeripheralBus.PackSubscribeArg(AudioStreamMask.Metering, 1));
        Assert.True(grantResp.Succeeded);

        var events = bus.DrainSinkEvents(75_000);
        Assert.Single(events);
        Assert.Equal(AudioEventTag.AudioMeterEvent, events[0].EventTag);
        Assert.Equal(AudioMeterEvent.ByteSize, events[0].Payload.Length);

        Assert.True(AudioMeterEvent.TryDecode(events[0].Payload.Span, out var meter));
        Assert.Equal(mixBus.NodeId, meter.NodeId);
        Assert.Equal(9U, meter.CoalescedQuanta);
        Assert.True(meter.PeakLTenthsMilli >= 10_000);
        Assert.True(meter.ClipAndFlags.HasFlag(AudioMeterFlags.PeakLeftClip));
        Assert.True(meter.ClipAndFlags.HasFlag(AudioMeterFlags.SpectrumValid));
    }

    // --- NORMATIVE NEGATIVE CONTROL #7 ---
    [Fact]
    public void NegativeControl7_HotUnplugAbortsAllInFlightPromisesAndReclaimsBuffersWithZeroLeaks()
    {
        var (bus, dsp, _, cap, desc) = CreateHarness();

        var input = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var capture = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.CaptureStream, 2, SampleFormat.Float32Planar));
        var output = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));
        var tap = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, output.NodeId, TapPoint.PostLimiter));

        var sinkCap = bus.RegisterSink(76_000);
        Assert.True(bus.Send(cap, AudioDspCommand.Subscribe, PeripheralBus.PackSubscribeArg(AudioStreamMask.All, 16), sinkCap.ToBytes()).Succeeded);

        var inBuf = AllocBuffer(bus, cap, 128, 2);
        var capBuf = AllocBuffer(bus, cap, 128, 2);
        var tapBuf = AllocBuffer(bus, cap, 128, 2);

        var rIn = bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(inBuf, input.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());
        var rCap = bus.Send(cap, AudioDspCommand.PostCaptureBuffer, payload: new AudioBufferSubmission(capBuf, capture.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());
        var rTap = bus.Send(cap, AudioDspCommand.PostTapBuffer, payload: new AudioBufferSubmission(tapBuf, tap.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());

        Assert.True(dsp.TryGetBufferPromise(rIn.ScalarResult, out var pIn));
        Assert.True(dsp.TryGetBufferPromise(rCap.ScalarResult, out var pCap));
        Assert.True(dsp.TryGetBufferPromise(rTap.ScalarResult, out var pTap));
        Assert.Equal(3, dsp.InFlightPromiseCount);

        var genBefore = dsp.Generation;
        Assert.True(bus.DetachPeripheral(desc.DeviceId));

        // Generation bumped, all promises aborted with DeviceDisconnected, subscription cancelled, zero leaked buffers/slots
        Assert.True(dsp.Generation > genBefore);
        Assert.False(dsp.Subscription.IsSubscribed);
        Assert.Equal(0, dsp.InFlightPromiseCount);
        Assert.Equal(0UL, bus.Buffers.GetDeviceAllocatedBytes(dsp.ActorId));
        Assert.Equal(0, bus.Buffers.LiveBufferCount);

        foreach (var p in new[] { pIn!, pCap!, pTap! })
        {
            Assert.True(p.IsCompleted);
            Assert.False(p.Succeeded);
            Assert.Equal(HardwareErrorCodes.DeviceDisconnected, p.ErrorCode);
        }

        // Subsequent command using stale cap fails closed with DeviceDisconnected
        var afterDetach = bus.Send(cap, AudioDspCommand.GetDspInfo);
        Assert.False(afterDetach.Succeeded);
        Assert.Equal(HardwareErrorCodes.DeviceDisconnected, afterDetach.ErrorCode);
    }

    [Fact]
    public void TapPoints_ScopedCapabilities_XRunIsolation_And_HotplugEndpoints()
    {
        var (bus, dsp, backend, cap, _) = CreateHarness();

        // ConfigureDsp valid + invalid
        var infoResp = bus.Send(cap, AudioDspCommand.GetDspInfo);
        Assert.True(infoResp.Succeeded);
        Assert.True(DspInfo.TryDecode(infoResp.PayloadBytes.Span, out var info));
        Assert.Equal(48_000U, info.SampleRateHz);
        Assert.Equal(128, info.QuantumFrames);

        var epResp = bus.Send(cap, AudioDspCommand.ListEndpoints);
        Assert.True(epResp.Succeeded);
        Assert.True(AudioEndpointDescriptor.TryDecodeList(epResp.PayloadBytes.Span, out var eps));
        Assert.Equal(3, eps.Length);

        Assert.True(bus.Send(cap, AudioDspCommand.ConfigureDsp, payload: new DspConfig(48_000, 128, 900).Encode()).Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.ConfigureDsp, payload: new DspConfig(12_345, 0, 0).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.ConfigureDsp, payload: new DspConfig(0, 100, 0).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.ConfigureDsp, payload: new DspConfig(0, 0, 50).Encode()).ErrorCode);

        // Create Input -> OutputBus with FX + 3 taps (PreFader, PostFader, PostLimiter)
        var input = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var capture = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.CaptureStream, 2, SampleFormat.Float32Planar));
        var output = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));
        var tapPre = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, output.NodeId, TapPoint.PreFader));
        var tapPost = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, output.NodeId, TapPoint.PostFader));
        var tapLim = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, output.NodeId, TapPoint.PostLimiter));

        // Route input -> output with 2.0 gain (hot signal -> triggers limiter at 0.900 ceiling!)
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(input.NodeId, output.NodeId, 2.0f, 0.0f, 0).Encode()).Succeeded);
        // Set Bus FX on output: 0.75 gain biquad so PostFader == 0.75 * PreFader
        Assert.True(bus.Send(cap, AudioDspCommand.SetBusFx, payload: new SetBusFxRequest(output.NodeId, [new BiquadCoefficients(0.75f, 0f, 0f, 0f, 0f)]).Encode()).Succeeded);

        // Attenuated node-scoped capabilities
        var inputCap = new AudioInputCap(bus, dsp, cap, input.NodeId, input.Generation, allowSpatialUpdates: false);
        var captureCap = new AudioCaptureCap(bus, dsp, cap, capture.NodeId, capture.Generation);
        var tapPreCap = new AudioTapCap(bus, dsp, cap, tapPre.NodeId, tapPre.Generation, allowRawBuffers: true);
        var tapMeterOnlyCap = new AudioTapCap(bus, dsp, cap, tapLim.NodeId, tapLim.Generation, allowRawBuffers: false);

        // Scoped cap rejects cross-node & unauthorized ops
        Assert.Equal(HardwareErrorCodes.PermissionDenied, inputCap.SetSpatialSource(output.NodeId, 1, 0, 0).ErrorCode);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, tapMeterOnlyCap.AllocAudioBuffer(128, 2, SampleFormat.Float32Planar).ErrorCode);

        var inBufResp = inputCap.AllocAudioBuffer(128, 2, SampleFormat.Float32Planar);
        Assert.True(inBufResp.Succeeded);
        BufferCap.TryReadFrom(inBufResp.PayloadBytes.Span, out var inBuf);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, inputCap.SubmitInputBufferForNode(new AudioBufferSubmission(inBuf, output.NodeId, 128, 2, SampleFormat.Float32Planar)).ErrorCode);

        // Fill input with 0.8f constant -> PreFader=1.6f, PostFader=1.2f, PostLimiter<=0.9f
        Assert.True(bus.Buffers.TryGetComputeSpan(inBuf, requireWrite: true, out var inSpan, out _));
        for (var ch = 0; ch < 2; ch++)
        {
            for (var f = 0; f < 128; f++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(inSpan.Slice((ch * 512) + (f * 4), 4), 0.8f);
            }
        }

        var preBuf = AllocBuffer(bus, cap, 128, 2);
        var postBuf = AllocBuffer(bus, cap, 128, 2);
        var limBuf = AllocBuffer(bus, cap, 128, 2);
        var capBuf = AllocBuffer(bus, cap, 128, 2);

        Assert.True(inputCap.SubmitInputBuffer(inBuf, 128, 2, SampleFormat.Float32Planar).Succeeded);
        Assert.True(tapPreCap.PostTapBuffer(preBuf, 128, 2, SampleFormat.Float32Planar).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.PostTapBuffer, payload: new AudioBufferSubmission(postBuf, tapPost.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.PostTapBuffer, payload: new AudioBufferSubmission(limBuf, tapLim.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).Succeeded);
        Assert.True(captureCap.PostCaptureBuffer(capBuf, 128, 2, SampleFormat.Float32Planar).Succeeded);

        // Subscribe to all streams
        var sinkCap = bus.RegisterSink(77_000);
        Assert.True(bus.Send(cap, AudioDspCommand.Subscribe, PeripheralBus.PackSubscribeArg(AudioStreamMask.All, 64), sinkCap.ToBytes()).Succeeded);
        Assert.True(captureCap.ConfigureMetering(1, true).Succeeded);
        Assert.True(tapMeterOnlyCap.ConfigureMetering(1, true).Succeeded);

        dsp.ProcessQuantum();

        Assert.True(bus.Buffers.TryGetComputeSpan(preBuf, requireWrite: false, out var preSpan, out _));
        Assert.True(bus.Buffers.TryGetComputeSpan(postBuf, requireWrite: false, out var postSpan, out _));
        Assert.True(bus.Buffers.TryGetComputeSpan(limBuf, requireWrite: false, out var limSpan, out _));

        var preVal = BinaryPrimitives.ReadSingleLittleEndian(preSpan.Slice(0, 4));
        var postVal = BinaryPrimitives.ReadSingleLittleEndian(postSpan.Slice(0, 4));
        var limVal = BinaryPrimitives.ReadSingleLittleEndian(limSpan.Slice(0, 4));

        Assert.Equal(1.6f, preVal, precision: 3);
        Assert.Equal(1.2f, postVal, precision: 3);
        Assert.InRange(limVal, 0.76f, 0.9001f);

        // Second quantum without submitting input or tap buffers -> non-blocking underrun + overrun!
        dsp.ProcessQuantum();
        Assert.True(dsp.StatsSnapshot.UnderrunCount >= 1);
        Assert.True(dsp.StatsSnapshot.OverrunCount >= 1);

        // Post capture buffer after 1 dropped quantum -> reports DroppedQuanta == 1
        var capResp2 = captureCap.PostCaptureBuffer(capBuf, 128, 2, SampleFormat.Float32Planar);
        Assert.True(dsp.TryGetBufferPromise(capResp2.ScalarResult, out var capPromise2));
        dsp.ProcessQuantum();
        Assert.True(capPromise2!.IsCompleted && capPromise2.Succeeded);
        Assert.Equal(1U, capPromise2.Value.DroppedQuanta);
        Assert.True(capPromise2.Value.StatusFlags.HasFlag(AudioBufferStatusFlags.Overrun));

        // Hot-plug endpoint disconnect & reconnect on fixed DSP: OutputBus keeps ticking silently
        Assert.True(dsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, connected: false, reason: 1));
        var seqBefore = dsp.QuantumSequence;
        dsp.ProcessQuantum();
        Assert.Equal(seqBefore + 1, dsp.QuantumSequence);
        Assert.True(dsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, connected: true));

        var evts = bus.DrainSinkEvents(77_000);
        Assert.Contains(evts, static e => e.EventTag == AudioEventTag.EndpointDisconnected);
        Assert.Contains(evts, static e => e.EventTag == AudioEventTag.EndpointConnected);
        Assert.Contains(evts, static e => e.EventTag == AudioEventTag.QuantumTick);
        Assert.Contains(evts, static e => e.EventTag == AudioEventTag.XRunTelemetry);

        // Graceful RemoveRoute with ramp-down detaches automatically after ramp completes
        Assert.True(bus.Send(cap, AudioDspCommand.RemoveRoute, payload: new RemoveRouteRequest(input.NodeId, output.NodeId, RampFrames: 64).Encode()).Succeeded);
        dsp.ProcessQuantum();
        Assert.Equal(0U, dsp.StatsSnapshot.ActiveRoutes);

        // DestroyNode revokes scoped caps in O(1) and cleans dependent taps
        tapMeterOnlyCap.Revoke();
        Assert.Equal(HardwareErrorCodes.Revoked, tapMeterOnlyCap.ConfigureMetering(1).ErrorCode);

        Assert.True(bus.Send(cap, AudioDspCommand.DestroyNode, argument: input.NodeId).Succeeded);
        Assert.Equal(HardwareErrorCodes.Revoked, inputCap.SubmitInputBuffer(inBuf, 128, 2, SampleFormat.Float32Planar).ErrorCode);
        Assert.True(bus.Send(cap, AudioDspCommand.FreeAudioBuffer, payload: inBuf.ToBytes()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.Unsubscribe, argument: AudioStreamMask.All).Succeeded);
    }

    [Fact]
    public void CrossGridDeterministicReplay_1x1_Vs_4x4_ProducesBitIdenticalOutputAndTapHashes()
    {
        var (log1x1, outHash1x1, tapHash1x1) = RunAudioScenario(meshWidth: 1, meshHeight: 1, replayInput: null);
        var (_, outHash4x4, tapHash4x4) = RunAudioScenario(meshWidth: 4, meshHeight: 4, replayInput: log1x1);

        Assert.Equal(outHash1x1, outHash4x4);
        Assert.Equal(tapHash1x1, tapHash4x4);
        Assert.True(log1x1.IoReplies.Length > 0);
        Assert.True(log1x1.MergeChoices.Length > 0);
    }

    [Fact]
    public void WorkbenchViewModel_AudioDspInspector_StepsQuantum_UpdatesMeters_And_TogglesBridge()
    {
        using var vm = new WorkbenchViewModel();
        Assert.Contains(vm.Devices, static d => d.DeviceKind == DeviceKind.AudioDsp);
        Assert.Equal(16, vm.AudioSpectrumBands.Count);
        Assert.False(vm.IsHostAudioBridgeEnabled);
        Assert.True(vm.IsAudioOutputConnected);

        vm.StepAudioQuantum(440.0f);
        Assert.Equal(1UL, vm.AudioQuantaProcessed);
        Assert.Contains("Peak L/R:", vm.AudioMeterReadout, StringComparison.Ordinal);
        Assert.Contains("Tap q=1", vm.AudioWaveformReadout, StringComparison.Ordinal);

        vm.ToggleHostAudioBridge();
        Assert.True(vm.IsHostAudioBridgeEnabled);
        Assert.Contains("HostAudioBridge", vm.AudioBackendMode, StringComparison.Ordinal);
        vm.StepAudioQuantum(880.0f);
        Assert.True(vm.AudioHostBridge.AvailableOutputSamples > 0);

        vm.ToggleAudioOutputEndpoint();
        Assert.False(vm.IsAudioOutputConnected);
        vm.ToggleAudioOutputEndpoint();
        Assert.True(vm.IsAudioOutputConnected);
    }

    private static (ReplayLog Log, ContentHash OutputHash, ContentHash TapHash) RunAudioScenario(
        int meshWidth,
        int meshHeight,
        ReplayLog? replayInput)
    {
        var template = new NetTemplate(
            "audio_replay_noop",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            [NodeDescriptor.ImmI32(1)],
            [new Wire(PortRef.Node(0, PortSlot.Principal), PortRef.Root(0))],
            []);
        var hashed = template with { ContentHash = LbcCodec.ComputeTemplateHash(template) };
        var container = new LaeradrContainer(LbcFormat.CurrentVersion, 0, [], [hashed], [], 0);
        var sim = new ChipSimulator(
            container,
            new SimulatorConfig(
                MeshWidth: meshWidth,
                MeshHeight: meshHeight,
                SlotsPerTile: 512,
                ActiveQueueCapacity: 128,
                ValidateContainer: true,
                EnableSpilling: false));
        var bus = new PeripheralBus(sim, replayInput);
        var backend = new VirtualAudioClockBackend();
        var dsp = new AudioDspEdgeActor(bus.Directory.AllocatePeripheralActorId(), bus.Buffers, bus.Clock, backend);
        var desc = bus.AttachPeripheral(dsp);

        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var cap);

        var sinkCap = bus.RegisterSink(78_000);
        bus.Send(cap, AudioDspCommand.Subscribe, PeripheralBus.PackSubscribeArg(AudioStreamMask.All, 64), sinkCap.ToBytes());

        var in0 = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var in1 = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 1, SampleFormat.Float32Planar));
        var mix = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        var output = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));
        var tap = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, output.NodeId, TapPoint.PostLimiter));

        bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(in0.NodeId, mix.NodeId, 0.6f, -0.2f, 32).Encode());
        bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(in1.NodeId, mix.NodeId, 0.8f, 0.0f, 32, SpatialMode.Spatial3D).Encode());
        bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mix.NodeId, output.NodeId, 0.9f, 0.0f, 0).Encode());
        bus.Send(cap, AudioDspCommand.SetSpatialSource, payload: new SetSpatialSourceRequest(in1.NodeId, mix.NodeId, 2.5f, 0.5f, -3.0f).Encode());
        bus.Send(cap, AudioDspCommand.SetListenerPose, payload: new SetListenerPoseRequest(0f, 0f, 0f, 0f, 0f, -1f, 0f, 1f, 0f).Encode());
        bus.Send(cap, AudioDspCommand.SetBusFx, payload: new SetBusFxRequest(
            mix.NodeId, [BiquadSection.CreateLowPass(4000f, 0.707f, 48_000)], CompressorEnabled: true, CompressorParams.Default).Encode());
        bus.Send(cap, AudioDspCommand.ConfigureMetering, payload: new ConfigureMeteringRequest(output.NodeId, 1, true).Encode());

        var b0 = AllocBuffer(bus, cap, 256, 2); // multi-quantum k=2
        var b1 = AllocBuffer(bus, cap, 128, 1);
        var bTap = AllocBuffer(bus, cap, 128, 2);

        WriteStereoSine(bus.Buffers, b0, 256, 440f, 0.5f);
        Assert.True(bus.Buffers.TryGetComputeSpan(b1, requireWrite: true, out var monoSpan, out _));
        for (var f = 0; f < 128; f++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(monoSpan.Slice(f * 4, 4), MathF.Sin(2f * MathF.PI * 880f * f / 48_000f) * 0.4f);
        }

        bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(b0, in0.NodeId, 256, 2, SampleFormat.Float32Planar).Encode());
        bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(b1, in1.NodeId, 128, 1, SampleFormat.Float32Planar).Encode());
        bus.Send(cap, AudioDspCommand.PostTapBuffer, payload: new AudioBufferSubmission(bTap, tap.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());

        dsp.ProcessQuantum();

        Assert.True(dsp.TryComputeNodePlanarSha256(output.NodeId, out var outHash));
        Assert.True(bus.Buffers.TryGetComputeSpan(bTap, requireWrite: false, out var tapBytes, out _));
        var tapHash = ContentHash.ComputeSha256(tapBytes);
        return (bus.ExportReplayLog(), outHash, tapHash);
    }
}
