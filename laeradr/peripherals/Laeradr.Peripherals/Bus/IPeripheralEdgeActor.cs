using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Bus;

/// <summary>
/// Common contract implemented by all Laeradr hardware peripheral edge-tile actors.
/// </summary>
public interface IPeripheralEdgeActor : IEdgeTileActor
{
    DeviceKind DeviceKind { get; }

    uint DescriptorFlags { get; }

    bool IsHotPluggable { get; }

    uint Revision { get; }

    ulong MaxBufferBytes { get; }

    uint DeviceId { get; set; }

    uint Generation { get; set; }

    DeviceState State { get; set; }

    /// <summary>
    /// Returns the required capability permissions for <paramref name="commandOrTag"/>,
    /// or <see langword="null"/> if the command opcode is unknown.
    /// </summary>
    CapPermissions? GetRequiredPermissions(ulong commandOrTag);

    /// <summary>
    /// Attaches the bus event-delivery sink callback used to push credit-gated events.
    /// </summary>
    void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback);

    /// <summary>
    /// Resets the device, cancels active subscriptions, aborts in-flight operations with
    /// <paramref name="abortErrorCode"/>, and reclaims all DMA buffers.
    /// </summary>
    void ResetDevice(ushort abortErrorCode);
}
