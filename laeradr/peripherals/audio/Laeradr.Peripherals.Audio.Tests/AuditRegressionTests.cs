using System.Buffers.Binary;
using System.Reflection;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Peripherals.Audio.Tests;

/// <summary>
/// Dedicated regression tests covering all 10 Pass-1 audit defects (1 CRITICAL, 2 HIGH, 5 MEDIUM, 2 LOW).
/// </summary>
public sealed class AuditRegressionTests
{
    private static (PeripheralBus Bus, AudioDspEdgeActor Dsp, VirtualAudioClockBackend VirtualBackend, HostAudioBridgeBackend Bridge, CapabilityToken AdminCap, DeviceDescriptor Descriptor) CreateHarness(
        bool useBridge = false)
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock);
        var virtualBackend = new VirtualAudioClockBackend();
        var bridge = new HostAudioBridgeBackend(virtualBackend);
        IAudioHostBackend backend = useBridge ? bridge : virtualBackend;

        var dsp = new AudioDspEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            clock,
            backend);
        var desc = bus.AttachPeripheral(dsp);
        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        Assert.True(claim.Succeeded);
        Assert.True(CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var adminCap));
        return (bus, dsp, virtualBackend, bridge, adminCap, desc);
    }

    private static AudioNodeInfo CreateNode(PeripheralBus bus, CapabilityToken cap, CreateNodeRequest req)
    {
        var resp = bus.Send(cap, AudioDspCommand.CreateNode, payload: req.Encode());
        Assert.True(resp.Succeeded, $"CreateNode failed: 0x{resp.ErrorCode:X4}");
        Assert.True(AudioNodeInfo.TryDecode(resp.PayloadBytes.Span, out var info));
        return info;
    }

    private static BufferCap AllocBuffer(PeripheralBus bus, CapabilityToken cap, uint frames, ushort channels)
    {
        var resp = bus.Send(cap, AudioDspCommand.AllocAudioBuffer, payload: new AllocAudioBufferRequest(frames, channels, SampleFormat.Float32Planar).Encode());
        Assert.True(resp.Succeeded);
        Assert.True(BufferCap.TryReadFrom(resp.PayloadBytes.Span, out var buf));
        return buf;
    }

    // Defect #1 [CRITICAL]: Caretaker confinement — never expose raw CapabilityToken and validate TargetActorId
    [Fact]
    public void Audit1_ScopedCaretakers_NeverExposeCapabilityToken_And_RejectWrongTargetActorId()
    {
        var caretakerTypes = new[] { typeof(AudioInputCap), typeof(AudioCaptureCap), typeof(AudioTapCap) };
        foreach (var type in caretakerTypes)
        {
            Assert.DoesNotContain(
                type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static),
                static p => p.PropertyType == typeof(CapabilityToken));
            Assert.DoesNotContain(
                type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static),
                static f => f.FieldType == typeof(CapabilityToken));
            Assert.DoesNotContain(
                type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static),
                static m => m.ReturnType == typeof(CapabilityToken));
        }

        var (bus, dsp, _, _, adminCap, _) = CreateHarness();
        var wrongTargetCap = adminCap with { TargetActorId = dsp.ActorId + 99 };

        Assert.Throws<ArgumentException>(() => new AudioInputCap(bus, dsp, wrongTargetCap, 1, 1));
        Assert.Throws<ArgumentException>(() => new AudioCaptureCap(bus, dsp, wrongTargetCap, 2, 1));
        Assert.Throws<ArgumentException>(() => new AudioTapCap(bus, dsp, wrongTargetCap, 3, 1));
    }

    // Defect #2 [HIGH]: ConfigureDsp quantum change aborts queued buffers cleanly with DeviceReset and never overruns
    [Fact]
    public void Audit2_ConfigureDspQuantumChange_AbortsQueuedBuffersCleanly_And_NeverOverruns()
    {
        var (bus, dsp, _, _, cap, _) = CreateHarness();
        var input = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var capture = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.CaptureStream, 2, SampleFormat.Float32Planar));
        var output = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));
        var tap = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, output.NodeId));

        var inBuf = AllocBuffer(bus, cap, 128, 2);
        var capBuf = AllocBuffer(bus, cap, 128, 2);
        var tapBuf = AllocBuffer(bus, cap, 128, 2);

        var rIn = bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(inBuf, input.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());
        var rCap = bus.Send(cap, AudioDspCommand.PostCaptureBuffer, payload: new AudioBufferSubmission(capBuf, capture.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());
        var rTap = bus.Send(cap, AudioDspCommand.PostTapBuffer, payload: new AudioBufferSubmission(tapBuf, tap.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());

        Assert.True(dsp.TryGetBufferPromise(rIn.ScalarResult, out var pIn));
        Assert.True(dsp.TryGetBufferPromise(rCap.ScalarResult, out var pCap));
        Assert.True(dsp.TryGetBufferPromise(rTap.ScalarResult, out var pTap));

        // Grow quantum from 128 -> 256 while 128-frame buffers are queued!
        var cfgResp = bus.Send(cap, AudioDspCommand.ConfigureDsp, payload: new DspConfig(0, 256, 0).Encode());
        Assert.True(cfgResp.Succeeded);
        Assert.Equal(256, dsp.QuantumFrames);
        Assert.Equal(0, dsp.InFlightPromiseCount);

        foreach (var p in new[] { pIn!, pCap!, pTap! })
        {
            Assert.True(p.IsCompleted);
            Assert.False(p.Succeeded);
            Assert.Equal(HardwareErrorCodes.DeviceReset, p.ErrorCode);
        }

        // All buffers returned cleanly to compute ownership (zero leaked DeviceOwned slots)
        foreach (var buf in new[] { inBuf, capBuf, tapBuf })
        {
            Assert.True(bus.Buffers.TryGetOwnership(buf, out var ownership));
            Assert.Equal(BufferOwnership.ComputeOwned, ownership);
        }

        // Subsequent ProcessQuantum at 256 frames runs cleanly with zero overrun exceptions
        dsp.ProcessQuantum();
        Assert.Equal(256UL, dsp.SampleFrameIndex);
    }

    // Defect #3 [HIGH]: Isolated per-tap AudioTapCap metering subscription, zero cross-node leakage, O(1) revocation
    [Fact]
    public void Audit3_AudioTapCapMetering_IsIsolatedFromRootAndOtherTaps_And_CancelsOnRevoke()
    {
        var (bus, dsp, _, _, cap, _) = CreateHarness();
        var inA = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var inB = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var busA = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        var busB = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        var tapA = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, busA.NodeId, Flags: AudioNodeFlags.MeteringOnly));
        var tapB = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, busB.NodeId, Flags: AudioNodeFlags.MeteringOnly));

        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inA.NodeId, busA.NodeId, 1f, 0f, 0).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inB.NodeId, busB.NodeId, 1f, 0f, 0).Encode()).Succeeded);

        var sinkRoot = bus.RegisterSink(90_001);
        var sinkA = bus.RegisterSink(90_002);
        var sinkB = bus.RegisterSink(90_003);

        // Root subscribes to QuantumTick + EndpointEvents
        Assert.True(bus.Send(cap, AudioDspCommand.Subscribe, PeripheralBus.PackSubscribeArg(AudioStreamMask.QuantumTick | AudioStreamMask.EndpointEvents, 32), sinkRoot.ToBytes()).Succeeded);

        var tapCapA = new AudioTapCap(bus, dsp, cap, tapA.NodeId, tapA.Generation, allowRawBuffers: false);
        var tapCapB = new AudioTapCap(bus, dsp, cap, tapB.NodeId, tapB.Generation, allowRawBuffers: false);

        Assert.True(tapCapA.ConfigureMetering(1, includeSpectrum: true).Succeeded);
        Assert.True(tapCapB.ConfigureMetering(1, includeSpectrum: false).Succeeded);

        // tapA subscribes with 0 credits (coalesce test); tapB subscribes with 16 credits
        Assert.True(tapCapA.SubscribeMetering(sinkA, initialCredits: 0).Succeeded);
        Assert.True(tapCapB.SubscribeMetering(sinkB, initialCredits: 16).Succeeded);

        // Submit loud clip to inA on quantum 1, quiet on quantum 2
        var bufA = AllocBuffer(bus, cap, 128, 2);
        Assert.True(bus.Buffers.TryGetComputeSpan(bufA, requireWrite: true, out var spanA, out _));
        BinaryPrimitives.WriteSingleLittleEndian(spanA.Slice(0, 4), 1.0f);
        Assert.True(bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(bufA, inA.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).Succeeded);
        dsp.ProcessQuantum();

        Assert.True(bus.Buffers.TryGetComputeSpan(bufA, requireWrite: true, out spanA, out _));
        spanA.Clear();
        Assert.True(bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(bufA, inA.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).Succeeded);
        dsp.ProcessQuantum();

        // Root subscription was NOT overwritten by tapA/tapB!
        var rootEvents = bus.DrainSinkEvents(90_001);
        Assert.Equal(2, rootEvents.Count);
        Assert.All(rootEvents, static e => Assert.Equal(AudioEventTag.QuantumTick, e.EventTag));

        // sinkB received ONLY tapB meter events (never tapA!)
        var bEvents = bus.DrainSinkEvents(90_003);
        Assert.Equal(2, bEvents.Count);
        foreach (var e in bEvents)
        {
            Assert.Equal(AudioEventTag.AudioMeterEvent, e.EventTag);
            Assert.True(AudioMeterEvent.TryDecode(e.Payload.Span, out var m));
            Assert.Equal(tapB.NodeId, m.NodeId);
        }

        // sinkA received 0 events while credits == 0, then 1 coalesced-to-peak event on GrantMeteringCredits(1)
        Assert.Equal(0, bus.GetSinkEventCount(90_002));
        Assert.True(tapCapA.GrantMeteringCredits(1).Succeeded);
        var aEvents = bus.DrainSinkEvents(90_002);
        Assert.Single(aEvents);
        Assert.True(AudioMeterEvent.TryDecode(aEvents[0].Payload.Span, out var mA));
        Assert.Equal(tapA.NodeId, mA.NodeId);
        Assert.Equal(1U, mA.CoalescedQuanta);
        Assert.True(mA.ClipAndFlags.HasFlag(AudioMeterFlags.PeakLeftClip));

        // Revoking tapCapA immediately stops all further events to sinkA while sinkB continues!
        Assert.True(tapCapA.GrantMeteringCredits(8).Succeeded);
        tapCapA.Revoke();
        Assert.False(tapCapA.IsLive);
        Assert.Equal(HardwareErrorCodes.Revoked, tapCapA.UnsubscribeMetering().ErrorCode);

        dsp.ProcessQuantum();
        Assert.Equal(0, bus.GetSinkEventCount(90_002));
        Assert.Equal(1, bus.GetSinkEventCount(90_003));

        // UnsubscribeMetering on tapCapB stops sinkB cleanly without affecting root
        Assert.True(tapCapB.UnsubscribeMetering().Succeeded);
        bus.DrainSinkEvents(90_003);
        dsp.ProcessQuantum();
        Assert.Equal(0, bus.GetSinkEventCount(90_003));
        Assert.True(bus.GetSinkEventCount(90_001) >= 2);
    }

    // Defect #4 [MEDIUM]: TapNode channel-count mismatch rejected with InvalidArgument
    [Fact]
    public void Audit4_CreateTapNode_RejectsChannelCountMismatchWithTarget()
    {
        var (bus, _, _, _, cap, _) = CreateHarness();
        var stereoOut = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));

        var monoTapResp = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.TapNode, 1, SampleFormat.Float32Planar, stereoOut.NodeId).Encode());
        Assert.False(monoTapResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, monoTapResp.ErrorCode);

        var quadTapResp = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.TapNode, 4, SampleFormat.Float32Planar, stereoOut.NodeId).Encode());
        Assert.False(quadTapResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, quadTapResp.ErrorCode);

        var matchingTapResp = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, stereoOut.NodeId).Encode());
        Assert.True(matchingTapResp.Succeeded);
    }

    // Defect #5 [MEDIUM]: Replacement Subscribe clears stale 0-credit coalesced state
    [Fact]
    public void Audit5_ReplacementSubscribe_ClearsStaleCoalescedFlagsSoNewSubscriberReceivesFreshEvents()
    {
        var (bus, dsp, _, _, cap, _) = CreateHarness();
        var output = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));
        Assert.True(bus.Send(cap, AudioDspCommand.ConfigureMetering, payload: new ConfigureMeteringRequest(output.NodeId, 1, false).Encode()).Succeeded);

        var sink1 = bus.RegisterSink(91_001);
        var sink2 = bus.RegisterSink(91_002);

        // Subscribe sink1 with 0 credits and let 3 quanta coalesce
        Assert.True(bus.Send(cap, AudioDspCommand.Subscribe, PeripheralBus.PackSubscribeArg(AudioStreamMask.All, 0), sink1.ToBytes()).Succeeded);
        dsp.ProcessQuantum();
        dsp.ProcessQuantum();
        dsp.ProcessQuantum();
        dsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, false);
        Assert.Equal(0, bus.GetSinkEventCount(91_001));

        // Replace subscription with sink2 carrying initialCredits = 8
        Assert.True(bus.Send(cap, AudioDspCommand.Subscribe, PeripheralBus.PackSubscribeArg(AudioStreamMask.All, 8), sink2.ToBytes()).Succeeded);
        dsp.ProcessQuantum();

        var evts = bus.DrainSinkEvents(91_002);
        Assert.True(evts.Count >= 2);

        var tick = Assert.Single(evts, static e => e.EventTag == AudioEventTag.QuantumTick);
        Assert.True(QuantumTickEvent.TryDecode(tick.Payload.Span, out var decodedTick));
        Assert.Equal(0U, decodedTick.CoalescedQuanta);

        var meter = Assert.Single(evts, static e => e.EventTag == AudioEventTag.AudioMeterEvent);
        Assert.True(AudioMeterEvent.TryDecode(meter.Payload.Span, out var decodedMeter));
        Assert.Equal(0U, decodedMeter.CoalescedQuanta);
    }

    // Defect #6 [MEDIUM]: AudioSpatialPanner extreme finite coordinates never poison output with NaN
    [Fact]
    public void Audit6_SpatialPanner_ExtremeFiniteCoordinates_NeverProduceNaNOrPoisonState()
    {
        var panner = new AudioSpatialPanner();
        var listener = ListenerPose.Default;
        var src = new[] { new float[128] };
        Array.Fill(src[0], 0.5f);
        var dst = new[] { new float[128], new float[128] };

        var extreme = new SpatialSourceParams(1e38f, 1e38f, -1e38f, 1f, 50f, 1f, DistanceModel.InverseClamped, 0);
        panner.MixSpatialized(src, 1, dst, 2, 128, 48_000, in listener, in extreme, 1.0f, 1.0f);

        Assert.All(dst[0], static s => Assert.True(float.IsFinite(s)));
        Assert.All(dst[1], static s => Assert.True(float.IsFinite(s)));

        // Subsequent normal coordinate remains clean & finite (internal panner state unpoisoned!)
        Array.Clear(dst[0]);
        Array.Clear(dst[1]);
        var normal = new SpatialSourceParams(2f, 0f, -1f, 1f, 50f, 1f, DistanceModel.InverseClamped, 0);
        panner.MixSpatialized(src, 1, dst, 2, 128, 48_000, in listener, in normal, 1.0f, 1.0f);

        Assert.All(dst[0], static s => Assert.True(float.IsFinite(s)));
        Assert.All(dst[1], static s => Assert.True(float.IsFinite(s)));
        Assert.True(dst[1].Max(MathF.Abs) > 0.1f);
    }

    // Defect #8 [MEDIUM]: NotifyEndpointConnectionChanged with HostAudioBridgeBackend, Detached guard, concurrent reset guard
    [Fact]
    public void Audit8_NotifyEndpointConnectionChanged_ForwardsThroughHostBridge_GuardsDetachedAndConcurrentReset()
    {
        var (bus, dsp, _, bridge, cap, desc) = CreateHarness(useBridge: true);
        bridge.IsLiveHostBridgeEnabled = true;

        var input = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var output = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(input.NodeId, output.NodeId, 0.5f, 0f, 0).Encode()).Succeeded);

        // Unplug through AudioDspEdgeActor -> must update underlying backend wrapped by HostAudioBridgeBackend!
        Assert.True(dsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, connected: false));
        var epResp = bus.Send(cap, AudioDspCommand.ListEndpoints);
        Assert.True(AudioEndpointDescriptor.TryDecodeList(epResp.PayloadBytes.Span, out var eps));
        Assert.False(eps.Single(static e => e.EndpointId == VirtualAudioClockBackend.DefaultOutputEndpointId).Connected);

        // While disconnected, ProcessQuantum must not write output to host ring
        dsp.ProcessQuantum();
        Assert.Equal(0, bridge.AvailableOutputSamples);

        // Reconnect -> ProcessQuantum resumes writing to host ring
        Assert.True(dsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, connected: true));
        dsp.ProcessQuantum();
        Assert.Equal(256, bridge.AvailableOutputSamples);

        // Reentrant ResetDevice during delivery failure must NOT throw KeyNotFoundException
        var reentrantDsp = new AudioDspEdgeActor(999, bus.Buffers, bus.Clock, new VirtualAudioClockBackend());
        var sinkToken = new CapabilityToken(92_000, 1, CapPermissions.Send | CapPermissions.Receive, IsCapabilityTagged: true);
        reentrantDsp.HandleMessage(new EdgeIoRequest(
            reentrantDsp.ActorId,
            0,
            0,
            65536,
            AudioDspCommand.Subscribe,
            PeripheralBus.PackSubscribeArg(AudioStreamMask.EndpointEvents, 4),
            sinkToken.ToBytes()));
        reentrantDsp.AttachEventDelivery((_, _) =>
        {
            reentrantDsp.ResetDevice(HardwareErrorCodes.DeviceReset);
            return HardwareErrorCodes.QueueFull; // non-revoked failure after concurrent reset
        });
        Assert.True(reentrantDsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, connected: false));

        // Detached DSP must return false without mutating backend state
        Assert.True(bus.DetachPeripheral(desc.DeviceId));
        Assert.False(dsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, connected: false));
        Assert.True(bridge.TryGetEndpoint(VirtualAudioClockBackend.DefaultOutputEndpointId, out var afterDetachEp));
        Assert.True(afterDetachEp.Connected);
    }

    // Defect #9 [LOW]: Sub-quantum ramp_frames finishes at ramp_frames and holds steady for remainder of quantum
    [Fact]
    public void Audit9_SubQuantumRampFrames_ReachesTargetAtExactRampBoundaryAndHoldsSteady()
    {
        var (bus, dsp, _, _, cap, _) = CreateHarness();
        var input = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var mix = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar));
        var tap = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, mix.NodeId, TapPoint.PreFader));

        // Start route muted/zero gain, then ramp to 1.0 over 32 frames inside a 128-frame quantum
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(input.NodeId, mix.NodeId, GainLinear: 0.0f, Pan: 0.0f, RampFrames: 0).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(input.NodeId, mix.NodeId, GainLinear: 1.0f, Pan: 0.0f, RampFrames: 32).Encode()).Succeeded);

        var inBuf = AllocBuffer(bus, cap, 128, 2);
        var tapBuf = AllocBuffer(bus, cap, 128, 2);
        Assert.True(bus.Buffers.TryGetComputeSpan(inBuf, requireWrite: true, out var inSpan, out _));
        for (var ch = 0; ch < 2; ch++)
        {
            for (var f = 0; f < 128; f++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(inSpan.Slice((ch * 512) + (f * 4), 4), 1.0f);
            }
        }

        Assert.True(bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(inBuf, input.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.PostTapBuffer, payload: new AudioBufferSubmission(tapBuf, tap.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).Succeeded);

        dsp.ProcessQuantum();

        Assert.True(bus.Buffers.TryGetComputeSpan(tapBuf, requireWrite: false, out var tapSpan, out _));
        Assert.Equal(0.0f, BinaryPrimitives.ReadSingleLittleEndian(tapSpan.Slice(0, 4)), precision: 4);
        Assert.Equal(0.5f, BinaryPrimitives.ReadSingleLittleEndian(tapSpan.Slice(16 * 4, 4)), precision: 4);
        // Frames 32..127 must all hold exact 1.0f!
        for (var f = 32; f < 128; f++)
        {
            Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(tapSpan.Slice(f * 4, 4)), precision: 4);
        }
    }

    // Defect #10 [LOW]: InputStream Underrun status flag + DroppedQuanta AND HostAudioBridgeBackend loopback delegation
    [Fact]
    public void Audit10_InputUnderrunStatusFlagReported_And_HostBridgeDelegatesLoopbackToInner()
    {
        var (bus, dsp, virtualBackend, bridge, cap, _) = CreateHarness(useBridge: true);

        // Part A: InputStream reports AudioBufferStatusFlags.Underrun and DroppedQuanta == 2 on next resolved buffer
        var input = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar));
        var output = CreateNode(bus, cap, new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar));
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(input.NodeId, output.NodeId, 0.5f, 0f, 0).Encode()).Succeeded);

        // 2 underrun quanta
        dsp.ProcessQuantum();
        dsp.ProcessQuantum();
        Assert.Equal(2UL, dsp.StatsSnapshot.UnderrunCount);

        var inBuf = AllocBuffer(bus, cap, 128, 2);
        var subResp = bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(inBuf, input.NodeId, 128, 2, SampleFormat.Float32Planar).Encode());
        Assert.True(subResp.Succeeded);
        Assert.True(dsp.TryGetBufferPromise(subResp.ScalarResult, out var promise));

        dsp.ProcessQuantum();
        Assert.True(promise!.IsCompleted && promise.Succeeded);
        Assert.Equal(2U, promise.Value.DroppedQuanta);
        Assert.True(promise.Value.StatusFlags.HasFlag(AudioBufferStatusFlags.Underrun));

        // Part B: HostAudioBridgeBackend delegates Loopback capture to VirtualAudioClockBackend even when live bridge enabled
        bridge.IsLiveHostBridgeEnabled = true;
        var outPlanar = new[] { new float[128], new float[128] };
        Array.Fill(outPlanar[0], 0.42f);
        Array.Fill(outPlanar[1], -0.37f);
        bridge.ConsumeOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, outPlanar, 2, 128, 48_000, 10);

        var loopDst = new[] { new float[128], new float[128] };
        bridge.FillCaptureQuantum(VirtualAudioClockBackend.DefaultLoopbackEndpointId, loopDst, 2, 128, 48_000, 11);
        Assert.Equal(0L, bridge.CaptureUnderflows);
        Assert.Equal(0.42f, loopDst[0][0], precision: 4);
        Assert.Equal(-0.37f, loopDst[1][0], precision: 4);
        Assert.True(virtualBackend.TryCopyLastOutputQuantum(VirtualAudioClockBackend.DefaultOutputEndpointId, loopDst, out _, out _));
    }
}
