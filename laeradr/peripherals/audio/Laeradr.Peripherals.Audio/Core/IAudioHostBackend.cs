namespace Laeradr.Peripherals.Audio.Core;

/// <summary>
/// Dual-mode host audio backend contract supporting both deterministic headless virtual clock simulation
/// (<see cref="VirtualAudioClockBackend"/>) and an optional lock-free interactive workbench host bridge
/// (<see cref="HostAudioBridgeBackend"/>).
/// </summary>
public interface IAudioHostBackend
{
    bool IsVirtualBackend { get; }

    IReadOnlyList<AudioEndpointDescriptor> GetEndpoints();

    bool TryGetEndpoint(uint endpointId, out AudioEndpointDescriptor endpoint);

    /// <summary>
    /// Updates connection state for a pluggable endpoint, returning <see langword="false"/> if unknown.
    /// </summary>
    bool TrySetEndpointConnected(uint endpointId, bool connected, out AudioEndpointDescriptor updated);

    /// <summary>
    /// Fills <paramref name="planarDestination"/> with <paramref name="frameCount"/> captured samples
    /// for <paramref name="endpointId"/> with zero heap allocations.
    /// </summary>
    void FillCaptureQuantum(
        uint endpointId,
        float[][] planarDestination,
        int channelCount,
        int frameCount,
        uint sampleRateHz,
        ulong quantumSeq);

    /// <summary>
    /// Consumes <paramref name="frameCount"/> final post-limiter output samples for <paramref name="endpointId"/>
    /// with zero heap allocations.
    /// </summary>
    void ConsumeOutputQuantum(
        uint endpointId,
        float[][] planarSource,
        int channelCount,
        int frameCount,
        uint sampleRateHz,
        ulong quantumSeq);
}
