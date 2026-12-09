using System.Buffers.Binary;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Laeradr.Peripherals.Audio.Tests;

public sealed class AudioDspEdgeCasesTests
{
    private sealed class ScriptedFaultInjector : IFaultInjector
    {
        public bool FailNextIo { get; set; }

        public ushort NextFailCode { get; set; } = HardwareErrorCodes.BufferFault;

        public int DelaySteps { get; set; }

        public bool PowerOffTile0 { get; set; }

        public bool ShouldDropFrame(ushort srcTileId, ushort dstTileId, ulong globalStep) => false;

        public bool ShouldReorderFrame(ushort srcTileId, ushort dstTileId, ulong globalStep) => false;

        public int GetIoDelaySteps(ushort edgeTileId, ulong reqSeq) => DelaySteps;

        public bool ShouldFailIo(ushort edgeTileId, ulong reqSeq, out ushort errorCode)
        {
            if (FailNextIo)
            {
                FailNextIo = false;
                errorCode = NextFailCode;
                return true;
            }

            errorCode = 0;
            return false;
        }

        public bool IsTilePoweredOff(ushort tileId, ulong globalStep) => PowerOffTile0 && tileId == 0;
    }

    private static (PeripheralBus Bus, AudioDspEdgeActor Dsp, VirtualAudioClockBackend Backend, CapabilityToken Cap) CreateCustom(
        AudioDspFeatureFlags features = AudioDspFeatureFlags.SupportsCapture
            | AudioDspFeatureFlags.SupportsSpatial3D
            | AudioDspFeatureFlags.SupportsBusFx
            | AudioDspFeatureFlags.SupportsPcmConversion
            | AudioDspFeatureFlags.SupportsInlineSpectrum
            | AudioDspFeatureFlags.SupportsHotplugEndpoints
            | AudioDspFeatureFlags.VirtualBackend,
        ushort maxInputs = 4,
        ushort maxCaptures = 2,
        ushort maxMixBuses = 2,
        ushort maxOutputs = 2,
        ushort maxTaps = 2,
        ushort maxRoutes = 4,
        ulong maxBufferBytes = 64 * 1024,
        IFaultInjector? faultInjector = null)
    {
        var clock = new ClockEdgeActor();
        var bus = new PeripheralBus(new ActorDirectory(), clock, faultInjector);
        var backend = new VirtualAudioClockBackend();
        var dsp = new AudioDspEdgeActor(
            bus.Directory.AllocatePeripheralActorId(),
            bus.Buffers,
            clock,
            backend,
            edgeTileId: 0,
            features: features,
            maxInputs: maxInputs,
            maxCaptures: maxCaptures,
            maxMixBuses: maxMixBuses,
            maxOutputs: maxOutputs,
            maxTaps: maxTaps,
            maxRoutes: maxRoutes,
            maxBufferBytes: maxBufferBytes);
        var desc = bus.AttachPeripheral(dsp);
        var claim = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: desc.DeviceId);
        CapabilityToken.TryReadFrom(claim.PayloadBytes.Span, out var cap);
        return (bus, dsp, backend, cap);
    }

    [Fact]
    public void DisabledFeatureFlags_And_MalformedPayloads_FailClosedWithContractViolationOrInvalidArgument()
    {
        var (bus, dsp, _, cap) = CreateCustom(features: AudioDspFeatureFlags.None);

        // Unknown command -> ContractViolation
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, 0x04FF).ErrorCode);

        // Capture disabled -> ContractViolation
        Assert.Equal(
            HardwareErrorCodes.ContractViolation,
            bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.CaptureStream, 2, SampleFormat.Float32Planar).Encode()).ErrorCode);

        // PCM conversion disabled -> InvalidArgument on PCM16
        Assert.Equal(
            HardwareErrorCodes.InvalidArgument,
            bus.Send(cap, AudioDspCommand.AllocAudioBuffer, payload: new AllocAudioBufferRequest(128, 2, SampleFormat.Pcm16Interleaved).Encode()).ErrorCode);

        // Spatial3D disabled -> ContractViolation
        Assert.Equal(
            HardwareErrorCodes.ContractViolation,
            bus.Send(cap, AudioDspCommand.SetSpatialSource, payload: new SetSpatialSourceRequest(1, 2, 0, 0, 0).Encode()).ErrorCode);
        Assert.Equal(
            HardwareErrorCodes.ContractViolation,
            bus.Send(cap, AudioDspCommand.SetListenerPose, payload: SetListenerPoseRequest.Default.Encode()).ErrorCode);

        // BusFx disabled -> ContractViolation
        Assert.Equal(
            HardwareErrorCodes.ContractViolation,
            bus.Send(cap, AudioDspCommand.SetBusFx, payload: new SetBusFxRequest(1, []).Encode()).ErrorCode);

        // Hotplug endpoints disabled -> returns false
        Assert.False(dsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, false));

        // Truncated payloads across commands -> ContractViolation
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, AudioDspCommand.ConfigureDsp, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, AudioDspCommand.AllocAudioBuffer, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, AudioDspCommand.FreeAudioBuffer, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, AudioDspCommand.CreateNode, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, AudioDspCommand.SetRoute, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, AudioDspCommand.RemoveRoute, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.ContractViolation, bus.Send(cap, AudioDspCommand.ConfigureMetering, payload: new byte[2]).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.DestroyNode, argument: 0).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.DestroyNode, argument: 999).ErrorCode);

        // Spatial3D route fails when feature disabled
        var inResp = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar).Encode());
        var outResp = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar).Encode());
        AudioNodeInfo.TryDecode(inResp.PayloadBytes.Span, out var inNode);
        AudioNodeInfo.TryDecode(outResp.PayloadBytes.Span, out var outNode);
        Assert.Equal(
            HardwareErrorCodes.ContractViolation,
            bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inNode.NodeId, outNode.NodeId, 1f, 0f, 0, SpatialMode.Spatial3D).Encode()).ErrorCode);
    }

    [Fact]
    public void CapacityLimits_MemoryBudget_QueueFull_And_ParameterValidation()
    {
        var (bus, dsp, _, cap) = CreateCustom(
            maxInputs: 1,
            maxCaptures: 1,
            maxMixBuses: 1,
            maxOutputs: 1,
            maxTaps: 1,
            maxRoutes: 1,
            maxBufferBytes: 2048);

        // Node creation validation errors
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 0, SampleFormat.Float32Planar).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar, TapPoint: (TapPoint)9).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar, QueueDepth: 1).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest((AudioNodeKind)99, 2, SampleFormat.Float32Planar).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.CaptureStream, 2, SampleFormat.Float32Planar, EndpointOrTargetId: 1).Encode()).ErrorCode); // ep 1 is output
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar, EndpointOrTargetId: 2).Encode()).ErrorCode); // ep 2 is input
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, EndpointOrTargetId: 999).Encode()).ErrorCode);

        // Hit node limits -> QueueFull
        var in1 = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar, QueueDepth: 2).Encode());
        Assert.True(in1.Succeeded);
        AudioNodeInfo.TryDecode(in1.PayloadBytes.Span, out var inInfo);
        Assert.Equal(HardwareErrorCodes.QueueFull, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar).Encode()).ErrorCode);

        Assert.True(bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.CaptureStream, 2, SampleFormat.Float32Planar).Encode()).Succeeded);
        Assert.Equal(HardwareErrorCodes.QueueFull, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.CaptureStream, 2, SampleFormat.Float32Planar).Encode()).ErrorCode);

        var mix1 = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar).Encode());
        Assert.True(mix1.Succeeded);
        AudioNodeInfo.TryDecode(mix1.PayloadBytes.Span, out var mixInfo);
        Assert.Equal(HardwareErrorCodes.QueueFull, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.MixBus, 2, SampleFormat.Float32Planar).Encode()).ErrorCode);

        var out1 = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar).Encode());
        Assert.True(out1.Succeeded);
        AudioNodeInfo.TryDecode(out1.PayloadBytes.Span, out var outInfo);
        Assert.Equal(HardwareErrorCodes.QueueFull, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar).Encode()).ErrorCode);

        Assert.True(bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, outInfo.NodeId).Encode()).Succeeded);
        Assert.Equal(HardwareErrorCodes.QueueFull, bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, outInfo.NodeId).Encode()).ErrorCode);

        // Route limit & validation errors
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inInfo.NodeId, outInfo.NodeId, GainLinear: 5.0f).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inInfo.NodeId, outInfo.NodeId, Pan: 2.0f).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inInfo.NodeId, outInfo.NodeId, RampFrames: 5000).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inInfo.NodeId, outInfo.NodeId, SpatialMode: (SpatialMode)9).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(outInfo.NodeId, inInfo.NodeId).Encode()).ErrorCode);

        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inInfo.NodeId, mixInfo.NodeId).Encode()).Succeeded);
        // Updating existing route succeeds idempotently even at MaxRoutes
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inInfo.NodeId, mixInfo.NodeId, GainLinear: 0.5f, Muted: true, RampFrames: 0).Encode()).Succeeded);
        // Adding second distinct route hits MaxRoutes -> QueueFull
        Assert.Equal(HardwareErrorCodes.QueueFull, bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(mixInfo.NodeId, outInfo.NodeId).Encode()).ErrorCode);

        // RemoveRoute validation + immediate detach (ramp_frames == 0)
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.RemoveRoute, payload: new RemoveRouteRequest(999, outInfo.NodeId).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.RemoveRoute, payload: new RemoveRouteRequest(inInfo.NodeId, mixInfo.NodeId, RampFrames: 5000).Encode()).ErrorCode);
        Assert.True(bus.Send(cap, AudioDspCommand.RemoveRoute, payload: new RemoveRouteRequest(inInfo.NodeId, mixInfo.NodeId, RampFrames: 0).Encode()).Succeeded);

        // OutOfDeviceMemory when exceeding 2048 B budget
        var b1 = bus.Send(cap, AudioDspCommand.AllocAudioBuffer, payload: new AllocAudioBufferRequest(128, 2, SampleFormat.Float32Planar).Encode());
        var b2 = bus.Send(cap, AudioDspCommand.AllocAudioBuffer, payload: new AllocAudioBufferRequest(128, 2, SampleFormat.Float32Planar).Encode());
        Assert.True(b1.Succeeded && b2.Succeeded);
        var b3 = bus.Send(cap, AudioDspCommand.AllocAudioBuffer, payload: new AllocAudioBufferRequest(128, 2, SampleFormat.Float32Planar).Encode());
        Assert.Equal(HardwareErrorCodes.OutOfDeviceMemory, b3.ErrorCode);

        // QueueFull on InputStream (depth = 2) + BufferFault on non-multiple frameCount + InvalidArgument on channel mismatch
        BufferCap.TryReadFrom(b1.PayloadBytes.Span, out var cap1);
        BufferCap.TryReadFrom(b2.PayloadBytes.Span, out var cap2);
        Assert.Equal(HardwareErrorCodes.BufferFault, bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(cap1, inInfo.NodeId, 100, 2, SampleFormat.Float32Planar).Encode()).ErrorCode);
        Assert.Equal(HardwareErrorCodes.InvalidArgument, bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(cap1, inInfo.NodeId, 128, 1, SampleFormat.Float32Planar).Encode()).ErrorCode);

        Assert.True(bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(cap1, inInfo.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(cap2, inInfo.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).Succeeded);
        Assert.Equal(HardwareErrorCodes.QueueFull, bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(cap2, inInfo.NodeId, 128, 2, SampleFormat.Float32Planar).Encode()).ErrorCode);

        // DestroyNode aborts queued promises with Revoked and returns buffers to compute
        Assert.True(bus.Send(cap, AudioDspCommand.DestroyNode, argument: inInfo.NodeId).Succeeded);
        Assert.Equal(0, dsp.InFlightPromiseCount);
        Assert.True(bus.Send(cap, AudioDspCommand.FreeAudioBuffer, payload: cap1.ToBytes()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.FreeAudioBuffer, payload: cap2.ToBytes()).Succeeded);
        Assert.False(dsp.TryComputeNodePlanarSha256(999, out _));
    }

    [Fact]
    public void MultichannelDirectMix_ZeroCreditEventCoalescing_And_FaultInjectorHooks()
    {
        var faults = new ScriptedFaultInjector();
        var (bus, dsp, _, cap) = CreateCustom(maxInputs: 4, maxOutputs: 4, maxRoutes: 8, maxBufferBytes: 1024 * 1024, faultInjector: faults);

        // Test 4-channel -> 4-channel AND 2-channel -> 1-channel downmix paths
        var in4 = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 4, SampleFormat.Float32Planar).Encode());
        var out4 = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 4, SampleFormat.Float32Planar).Encode());
        var out1 = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 1, SampleFormat.Float32Planar).Encode());
        AudioNodeInfo.TryDecode(in4.PayloadBytes.Span, out var in4Info);
        AudioNodeInfo.TryDecode(out4.PayloadBytes.Span, out var out4Info);
        AudioNodeInfo.TryDecode(out1.PayloadBytes.Span, out var out1Info);

        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(in4Info.NodeId, out4Info.NodeId, 0.5f, 0.25f, 256).Encode()).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(in4Info.NodeId, out1Info.NodeId, 0.5f, 0.0f, 0).Encode()).Succeeded);

        var b4Resp = bus.Send(cap, AudioDspCommand.AllocAudioBuffer, payload: new AllocAudioBufferRequest(128, 4, SampleFormat.Float32Planar).Encode());
        BufferCap.TryReadFrom(b4Resp.PayloadBytes.Span, out var b4);
        Assert.True(bus.Buffers.TryGetComputeSpan(b4, requireWrite: true, out var span4, out _));
        for (var ch = 0; ch < 4; ch++)
        {
            for (var f = 0; f < 128; f++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(span4.Slice((ch * 512) + (f * 4), 4), 0.4f);
            }
        }

        // Subscribe with 0 credits to test coalescing of QuantumTick, EndpointEvents, XRunTelemetry
        var sinkCap = bus.RegisterSink(79_000);
        Assert.True(bus.Send(cap, AudioDspCommand.Subscribe, PeripheralBus.PackSubscribeArg(AudioStreamMask.All, 0), sinkCap.ToBytes()).Succeeded);

        Assert.True(bus.Send(cap, AudioDspCommand.SubmitInputBuffer, payload: new AudioBufferSubmission(b4, in4Info.NodeId, 128, 4, SampleFormat.Float32Planar).Encode()).Succeeded);
        dsp.ProcessQuantum();
        // Second quantum triggers underrun + coalesces QuantumTick
        dsp.ProcessQuantum();
        dsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, false);
        dsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, true);

        Assert.Equal(0, bus.GetSinkEventCount(79_000));
        Assert.True(bus.Send(cap, AudioDspCommand.GrantCredits, PeripheralBus.PackSubscribeArg(AudioStreamMask.All, 8)).Succeeded);

        var flushed = bus.DrainSinkEvents(79_000);
        Assert.Contains(flushed, static e => e.EventTag == AudioEventTag.EndpointConnected);
        Assert.Contains(flushed, static e => e.EventTag == AudioEventTag.XRunTelemetry);
        var qTickEvt = Assert.Single(flushed, static e => e.EventTag == AudioEventTag.QuantumTick);
        Assert.True(QuantumTickEvent.TryDecode(qTickEvt.Payload.Span, out var qTick));
        Assert.Equal(1U, qTick.CoalescedQuanta);

        // Test IFaultInjector: ShouldFailIo + GetIoDelaySteps + IsTilePoweredOff
        faults.FailNextIo = true;
        faults.NextFailCode = HardwareErrorCodes.QueueFull;
        var failResp = bus.Send(cap, AudioDspCommand.GetDspStats);
        Assert.False(failResp.Succeeded);
        Assert.Equal(HardwareErrorCodes.QueueFull, failResp.ErrorCode);

        faults.DelaySteps = 2;
        var deferred = bus.SendDeferred(cap, AudioDspCommand.GetDspStats);
        Assert.False(deferred.IsCompleted);
        bus.AdvanceDelayedCommands();
        Assert.False(deferred.IsCompleted);
        bus.AdvanceDelayedCommands();
        Assert.True(deferred.IsCompleted && deferred.Succeeded);

        faults.PowerOffTile0 = true;
        Assert.Equal(1, bus.CheckTilePowerFaults(globalStep: 42));
        Assert.Equal(DeviceState.Detached, dsp.State);
    }

    [Fact]
    public void ScopedCapabilities_FullLifecycle_And_SpectrumBands16Equality()
    {
        var (bus, dsp, _, cap) = CreateCustom();
        var inResp = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar).Encode());
        var capResp = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.CaptureStream, 2, SampleFormat.Float32Planar).Encode());
        var outResp = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar).Encode());
        AudioNodeInfo.TryDecode(inResp.PayloadBytes.Span, out var inNode);
        AudioNodeInfo.TryDecode(capResp.PayloadBytes.Span, out var capNode);
        AudioNodeInfo.TryDecode(outResp.PayloadBytes.Span, out var outNode);

        var tapResp = bus.Send(cap, AudioDspCommand.CreateNode, payload: new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, outNode.NodeId).Encode());
        AudioNodeInfo.TryDecode(tapResp.PayloadBytes.Span, out var tapNode);
        Assert.True(bus.Send(cap, AudioDspCommand.SetRoute, payload: new SetRouteRequest(inNode.NodeId, outNode.NodeId, SpatialMode: SpatialMode.Spatial3D).Encode()).Succeeded);

        var inputCap = new AudioInputCap(bus, dsp, cap, inNode.NodeId, inNode.Generation, allowSpatialUpdates: true);
        var captureCap = new AudioCaptureCap(bus, dsp, cap, capNode.NodeId, capNode.Generation);
        var tapCap = new AudioTapCap(bus, dsp, cap, tapNode.NodeId, tapNode.Generation, allowRawBuffers: true);
        var tapMeterOnly = new AudioTapCap(bus, dsp, cap, tapNode.NodeId, tapNode.Generation, allowRawBuffers: false);

        Assert.Equal(inNode.NodeId, inputCap.NodeId);
        Assert.Equal(inNode.Generation, inputCap.NodeGeneration);
        Assert.True(inputCap.AllowSpatialUpdates);
        Assert.Equal(dsp.ActorId, inputCap.TargetActorId);
        Assert.Equal(CapPermissions.Send | CapPermissions.Write, inputCap.Permissions);
        Assert.True(inputCap.IsLive);

        Assert.Equal(capNode.NodeId, captureCap.NodeId);
        Assert.Equal(capNode.Generation, captureCap.NodeGeneration);
        Assert.Equal(dsp.ActorId, captureCap.TargetActorId);
        Assert.Equal(CapPermissions.Send | CapPermissions.Write | CapPermissions.Receive, captureCap.Permissions);
        Assert.True(captureCap.IsLive);

        Assert.Equal(tapNode.NodeId, tapCap.TapNodeId);
        Assert.Equal(tapNode.Generation, tapCap.NodeGeneration);
        Assert.True(tapCap.AllowRawBuffers);
        Assert.Equal(dsp.ActorId, tapCap.TargetActorId);
        Assert.Equal(CapPermissions.Send | CapPermissions.Write | CapPermissions.Receive, tapCap.Permissions);
        Assert.True(tapCap.IsLive);

        // Input spatial update + alloc/submit/free
        Assert.True(inputCap.SetSpatialSource(outNode.NodeId, 1f, 0f, -2f).Succeeded);
        var bInResp = inputCap.AllocAudioBuffer(128, 2, SampleFormat.Float32Planar);
        Assert.True(bInResp.Succeeded);
        BufferCap.TryReadFrom(bInResp.PayloadBytes.Span, out var bIn);
        Assert.True(inputCap.SubmitInputBufferForNode(new AudioBufferSubmission(bIn, inNode.NodeId, 128, 2, SampleFormat.Float32Planar)).Succeeded);

        // Capture alloc/post/free
        var bCapResp = captureCap.AllocAudioBuffer(128, 2, SampleFormat.Float32Planar);
        Assert.True(bCapResp.Succeeded);
        BufferCap.TryReadFrom(bCapResp.PayloadBytes.Span, out var bCap);
        Assert.True(captureCap.PostCaptureBuffer(bCap, 128, 2, SampleFormat.Float32Planar).Succeeded);

        // Tap alloc/post/subscribe/credits/free + metering-only restrictions
        var sinkCap = bus.RegisterSink(81_000);
        Assert.True(tapCap.SubscribeMetering(sinkCap, 4).Succeeded);
        Assert.True(tapCap.GrantMeteringCredits(4).Succeeded);
        var bTapResp = tapCap.AllocAudioBuffer(128, 2, SampleFormat.Float32Planar);
        Assert.True(bTapResp.Succeeded);
        BufferCap.TryReadFrom(bTapResp.PayloadBytes.Span, out var bTap);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, tapMeterOnly.PostTapBuffer(bTap, 128, 2, SampleFormat.Float32Planar).ErrorCode);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, tapMeterOnly.FreeAudioBuffer(bTap).ErrorCode);
        Assert.Equal(HardwareErrorCodes.PermissionDenied, tapCap.PostTapBufferForNode(new AudioBufferSubmission(bTap, outNode.NodeId, 128, 2, SampleFormat.Float32Planar)).ErrorCode);
        Assert.True(tapCap.PostTapBufferForNode(new AudioBufferSubmission(bTap, tapNode.NodeId, 128, 2, SampleFormat.Float32Planar)).Succeeded);

        dsp.ProcessQuantum();

        Assert.True(inputCap.FreeAudioBuffer(bIn).Succeeded);
        Assert.True(captureCap.FreeAudioBuffer(bCap).Succeeded);
        Assert.True(tapCap.FreeAudioBuffer(bTap).Succeeded);

        // Revoked paths after DestroyNode
        Assert.True(bus.Send(cap, AudioDspCommand.DestroyNode, argument: inNode.NodeId).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.DestroyNode, argument: capNode.NodeId).Succeeded);
        Assert.True(bus.Send(cap, AudioDspCommand.DestroyNode, argument: tapNode.NodeId).Succeeded);

        Assert.Equal(HardwareErrorCodes.Revoked, inputCap.AllocAudioBuffer(128, 2, SampleFormat.Float32Planar).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, inputCap.FreeAudioBuffer(bIn).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, inputCap.SubmitInputBufferForNode(new AudioBufferSubmission(bIn, inNode.NodeId, 128, 2, SampleFormat.Float32Planar)).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, inputCap.SetSpatialSource(outNode.NodeId, 0, 0, 0).ErrorCode);

        Assert.Equal(HardwareErrorCodes.Revoked, captureCap.AllocAudioBuffer(128, 2, SampleFormat.Float32Planar).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, captureCap.FreeAudioBuffer(bCap).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, captureCap.PostCaptureBuffer(bCap, 128, 2, SampleFormat.Float32Planar).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, captureCap.ConfigureMetering(1).ErrorCode);

        Assert.Equal(HardwareErrorCodes.Revoked, tapCap.AllocAudioBuffer(128, 2, SampleFormat.Float32Planar).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, tapCap.FreeAudioBuffer(bTap).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, tapCap.PostTapBuffer(bTap, 128, 2, SampleFormat.Float32Planar).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, tapCap.PostTapBufferForNode(new AudioBufferSubmission(bTap, tapNode.NodeId, 128, 2, SampleFormat.Float32Planar)).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, tapCap.SubscribeMetering(sinkCap, 1).ErrorCode);
        Assert.Equal(HardwareErrorCodes.Revoked, tapCap.GrantMeteringCredits(1).ErrorCode);

        // SpectrumBands16 value equality
        var s1 = default(SpectrumBands16);
        var s2 = default(SpectrumBands16);
        s1[0] = 42;
        s2[0] = 42;
        Assert.True(s1 == s2);
        Assert.False(s1 != s2);
        Assert.True(s1.Equals((object)s2));
        Assert.False(s1.Equals("other"));
        Assert.Equal(s1.GetHashCode(), s2.GetHashCode());
        s2[1] = 1;
        Assert.True(s1 != s2);
    }
}
