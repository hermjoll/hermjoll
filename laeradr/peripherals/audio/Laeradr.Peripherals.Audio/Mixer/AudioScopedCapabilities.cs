using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Audio.Mixer;

/// <summary>
/// Attenuated node-scoped playback capability caretaker (<c>AudioInputCap</c>, SPEC-HARDWARE-AUDIO-DSP Section 2.4).
/// Strictly confines a compartment to allocating/freeing buffers, submitting playback buffers on its own
/// <see cref="NodeId"/>, and optionally updating its own 3D spatial source pose. Never exposes its raw
/// underlying device <see cref="CapabilityToken"/>.
/// </summary>
public sealed class AudioInputCap
{
    private readonly PeripheralBus _bus;
    private readonly AudioDspEdgeActor _dsp;
    private readonly CapabilityToken _attenuatedCap;

    public AudioInputCap(
        PeripheralBus bus,
        AudioDspEdgeActor dsp,
        CapabilityToken rootOrAttenuatableCap,
        uint nodeId,
        uint nodeGeneration,
        bool allowSpatialUpdates = true)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(dsp);
        if (rootOrAttenuatableCap.TargetActorId != dsp.ActorId)
        {
            throw new ArgumentException("Capability target actor ID does not match the AudioDspEdgeActor.", nameof(rootOrAttenuatableCap));
        }

        _bus = bus;
        _dsp = dsp;
        NodeId = nodeId;
        NodeGeneration = nodeGeneration;
        AllowSpatialUpdates = allowSpatialUpdates;
        _attenuatedCap = rootOrAttenuatableCap.Attenuate(CapPermissions.Send | CapPermissions.Write);
    }

    public uint NodeId { get; }

    public uint NodeGeneration { get; }

    public bool AllowSpatialUpdates { get; }

    public uint TargetActorId => _attenuatedCap.TargetActorId;

    public CapPermissions Permissions => _attenuatedCap.Permissions;

    public bool IsLive => IsNodeLive();

    public EdgeIoResponse AllocAudioBuffer(uint frameCount, ushort channelCount, SampleFormat format)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _bus.Send(
            _attenuatedCap,
            AudioDspCommand.AllocAudioBuffer,
            payload: new AllocAudioBufferRequest(frameCount, channelCount, format).Encode());
    }

    public EdgeIoResponse FreeAudioBuffer(BufferCap buffer)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _bus.Send(_attenuatedCap, AudioDspCommand.FreeAudioBuffer, payload: buffer.ToBytes());
    }

    public EdgeIoResponse SubmitInputBuffer(BufferCap buffer, uint frameCount, ushort channelCount, SampleFormat format, uint flags = 0)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _bus.Send(
            _attenuatedCap,
            AudioDspCommand.SubmitInputBuffer,
            payload: new AudioBufferSubmission(buffer, NodeId, frameCount, channelCount, format, flags).Encode());
    }

    public EdgeIoResponse SubmitInputBufferForNode(AudioBufferSubmission submission)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        if (submission.NodeId != NodeId)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        return _bus.Send(_attenuatedCap, AudioDspCommand.SubmitInputBuffer, payload: submission.Encode());
    }

    public EdgeIoResponse SetSpatialSource(
        uint dstNodeId,
        float x,
        float y,
        float z,
        float refDistance = 1.0f,
        float maxDistance = 50.0f,
        float rolloff = 1.0f,
        DistanceModel distanceModel = DistanceModel.InverseClamped,
        ushort hrtfProfileId = 0)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        if (!AllowSpatialUpdates)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        var req = new SetSpatialSourceRequest(NodeId, dstNodeId, x, y, z, refDistance, maxDistance, rolloff, distanceModel, hrtfProfileId);
        return _bus.Send(_attenuatedCap, AudioDspCommand.SetSpatialSource, payload: req.Encode());
    }

    private bool IsNodeLive() => _dsp.IsNodeGenerationValid(NodeId, NodeGeneration, AudioNodeKind.InputStream);
}

/// <summary>
/// Attenuated node-scoped capture capability caretaker (<c>AudioCaptureCap</c>, SPEC-HARDWARE-AUDIO-DSP Section 2.4).
/// Strictly confines a compartment to reading captured PCM and metering on its bound <see cref="NodeId"/>.
/// Never exposes its raw underlying device <see cref="CapabilityToken"/>.
/// </summary>
public sealed class AudioCaptureCap
{
    private readonly PeripheralBus _bus;
    private readonly AudioDspEdgeActor _dsp;
    private readonly CapabilityToken _attenuatedCap;

    public AudioCaptureCap(
        PeripheralBus bus,
        AudioDspEdgeActor dsp,
        CapabilityToken rootOrAttenuatableCap,
        uint nodeId,
        uint nodeGeneration)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(dsp);
        if (rootOrAttenuatableCap.TargetActorId != dsp.ActorId)
        {
            throw new ArgumentException("Capability target actor ID does not match the AudioDspEdgeActor.", nameof(rootOrAttenuatableCap));
        }

        _bus = bus;
        _dsp = dsp;
        NodeId = nodeId;
        NodeGeneration = nodeGeneration;
        _attenuatedCap = rootOrAttenuatableCap.Attenuate(CapPermissions.Send | CapPermissions.Write | CapPermissions.Receive);
    }

    public uint NodeId { get; }

    public uint NodeGeneration { get; }

    public uint TargetActorId => _attenuatedCap.TargetActorId;

    public CapPermissions Permissions => _attenuatedCap.Permissions;

    public bool IsLive => IsNodeLive();

    public EdgeIoResponse AllocAudioBuffer(uint frameCount, ushort channelCount, SampleFormat format)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _bus.Send(
            _attenuatedCap,
            AudioDspCommand.AllocAudioBuffer,
            payload: new AllocAudioBufferRequest(frameCount, channelCount, format).Encode());
    }

    public EdgeIoResponse FreeAudioBuffer(BufferCap buffer)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _bus.Send(_attenuatedCap, AudioDspCommand.FreeAudioBuffer, payload: buffer.ToBytes());
    }

    public EdgeIoResponse PostCaptureBuffer(BufferCap buffer, uint frameCount, ushort channelCount, SampleFormat format, uint flags = 0)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _bus.Send(
            _attenuatedCap,
            AudioDspCommand.PostCaptureBuffer,
            payload: new AudioBufferSubmission(buffer, NodeId, frameCount, channelCount, format, flags).Encode());
    }

    public EdgeIoResponse ConfigureMetering(ushort intervalQuanta, bool includeSpectrum = true)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _bus.Send(
            _attenuatedCap,
            AudioDspCommand.ConfigureMetering,
            payload: new ConfigureMeteringRequest(NodeId, intervalQuanta, includeSpectrum).Encode());
    }

    private bool IsNodeLive() => _dsp.IsNodeGenerationValid(NodeId, NodeGeneration, AudioNodeKind.CaptureStream);
}

/// <summary>
/// Strictly read-only programmatic UI / compartment audio inspection capability caretaker
/// (<c>AudioTapCap</c>, SPEC-HARDWARE-AUDIO-DSP Section 2.4). Owns an isolated per-tap metering
/// subscription that never overwrites the root DSP subscription and is revocable in <c>O(1)</c>
/// via <see cref="Revoke"/> or <c>DestroyNode</c>. Never exposes its raw underlying <see cref="CapabilityToken"/>.
/// </summary>
public sealed class AudioTapCap
{
    private readonly PeripheralBus _bus;
    private readonly AudioDspEdgeActor _dsp;
    private readonly CapabilityToken _attenuatedCap;
    private bool _revoked;

    public AudioTapCap(
        PeripheralBus bus,
        AudioDspEdgeActor dsp,
        CapabilityToken rootOrAttenuatableCap,
        uint tapNodeId,
        uint nodeGeneration,
        bool allowRawBuffers = true)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(dsp);
        if (rootOrAttenuatableCap.TargetActorId != dsp.ActorId)
        {
            throw new ArgumentException("Capability target actor ID does not match the AudioDspEdgeActor.", nameof(rootOrAttenuatableCap));
        }

        _bus = bus;
        _dsp = dsp;
        TapNodeId = tapNodeId;
        NodeGeneration = nodeGeneration;
        AllowRawBuffers = allowRawBuffers;

        var perms = allowRawBuffers
            ? CapPermissions.Send | CapPermissions.Write | CapPermissions.Receive
            : CapPermissions.Send | CapPermissions.Receive;
        _attenuatedCap = rootOrAttenuatableCap.Attenuate(perms);
    }

    public uint TapNodeId { get; }

    public uint NodeGeneration { get; }

    public bool AllowRawBuffers { get; }

    public uint TargetActorId => _attenuatedCap.TargetActorId;

    public CapPermissions Permissions => _attenuatedCap.Permissions;

    public bool IsLive => IsNodeLive();

    /// <summary>
    /// Immediately revokes this tap capability caretaker in <c>O(1)</c> and cancels its isolated
    /// per-tap metering subscription so zero further events can fire.
    /// </summary>
    public void Revoke()
    {
        _revoked = true;
        _dsp.CancelScopedTapMetering(TapNodeId, NodeGeneration);
    }

    public EdgeIoResponse AllocAudioBuffer(uint frameCount, ushort channelCount, SampleFormat format)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        if (!AllowRawBuffers)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        return _bus.Send(
            _attenuatedCap,
            AudioDspCommand.AllocAudioBuffer,
            payload: new AllocAudioBufferRequest(frameCount, channelCount, format).Encode());
    }

    public EdgeIoResponse FreeAudioBuffer(BufferCap buffer)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        if (!AllowRawBuffers)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        return _bus.Send(_attenuatedCap, AudioDspCommand.FreeAudioBuffer, payload: buffer.ToBytes());
    }

    public EdgeIoResponse PostTapBuffer(BufferCap buffer, uint frameCount, ushort channelCount, SampleFormat format, uint flags = 0)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        if (!AllowRawBuffers)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        return _bus.Send(
            _attenuatedCap,
            AudioDspCommand.PostTapBuffer,
            payload: new AudioBufferSubmission(buffer, TapNodeId, frameCount, channelCount, format, flags).Encode());
    }

    public EdgeIoResponse PostTapBufferForNode(AudioBufferSubmission submission)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        if (!AllowRawBuffers || submission.NodeId != TapNodeId)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        return _bus.Send(_attenuatedCap, AudioDspCommand.PostTapBuffer, payload: submission.Encode());
    }

    public EdgeIoResponse ConfigureMetering(ushort intervalQuanta, bool includeSpectrum = true)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _bus.Send(
            _attenuatedCap,
            AudioDspCommand.ConfigureMetering,
            payload: new ConfigureMeteringRequest(TapNodeId, intervalQuanta, includeSpectrum).Encode());
    }

    /// <summary>
    /// Subscribes an isolated per-tap metering stream delivering ONLY <see cref="AudioMeterEvent"/>s
    /// for <see cref="TapNodeId"/> without disturbing the DSP's root subscription or other taps.
    /// </summary>
    public EdgeIoResponse SubscribeMetering(CapabilityToken sinkCap, uint initialCredits)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _dsp.SubscribeScopedTapMetering(_attenuatedCap, TapNodeId, NodeGeneration, sinkCap, initialCredits);
    }

    /// <summary>
    /// Replenishes credits on this tap's isolated metering stream and flushes any coalesced-to-peak meter event.
    /// </summary>
    public EdgeIoResponse GrantMeteringCredits(uint deltaCredits)
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _dsp.GrantScopedTapMeteringCredits(_attenuatedCap, TapNodeId, NodeGeneration, deltaCredits);
    }

    /// <summary>
    /// Unsubscribes this tap's isolated metering stream without affecting the root subscription.
    /// </summary>
    public EdgeIoResponse UnsubscribeMetering()
    {
        if (!IsNodeLive())
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
        }

        return _dsp.UnsubscribeScopedTapMetering(_attenuatedCap, TapNodeId, NodeGeneration);
    }

    private bool IsNodeLive() => !_revoked && _dsp.IsNodeGenerationValid(TapNodeId, NodeGeneration, AudioNodeKind.TapNode);
}
