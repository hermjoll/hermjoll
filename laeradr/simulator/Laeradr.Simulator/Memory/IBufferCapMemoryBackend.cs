using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Memory;

/// <summary>
/// Capability-gated off-chip/DMA memory backend decoupling <see cref="ChipSimulator"/> from
/// <c>Laeradr.Peripherals</c> so compute tiles execute <c>EXT_MEM</c> operations directly over
/// flat <c>BufferCap</c> spans with zero heap allocations and fail-closed ownership/bounds checks.
/// </summary>
public interface IBufferCapMemoryBackend
{
    /// <summary>
    /// Validates <c>(bufferId, generation)</c>, <c>ComputeOwned</c> exclusivity, caller permissions,
    /// and strict byte bounds, returning a direct zero-allocation <see cref="Span{T}"/> slice.
    /// </summary>
    bool TryAccessComputeBuffer(
        uint bufferId,
        uint generation,
        CapPermissions callerPermissions,
        bool requireWrite,
        int byteOffset,
        int byteLength,
        out Span<byte> slice,
        out ushort errorCode);
}
