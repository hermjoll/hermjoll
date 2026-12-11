using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Observability;

/// <summary>
/// Request delivered to an edge-tile hardware I/O actor over the universal CAP + SEND messaging fabric.
/// <see cref="CapabilityPermissions"/> carries the authoritative hardware-verified permissions from
/// the sender's tagged <c>CAP</c> at <c>SEND.p</c> (never attacker-controlled payload bytes).
/// </summary>
public readonly record struct EdgeIoRequest(
    uint ActorId,
    ushort EdgeTileId,
    ulong RequestSequence,
    uint SenderId,
    ulong CommandOrTag,
    ulong Argument,
    ReadOnlyMemory<byte> Payload,
    CapPermissions CapabilityPermissions = CapPermissions.None);

/// <summary>
/// Response returned by an edge-tile hardware I/O actor.
/// </summary>
public readonly record struct EdgeIoResponse(
    bool Succeeded,
    ushort ErrorCode,
    ulong ScalarResult,
    ReadOnlyMemory<byte> PayloadBytes)
{
    public static EdgeIoResponse OkScalar(ulong value, ReadOnlyMemory<byte> payloadBytes = default) =>
        new(true, 0, value, payloadBytes);

    public static EdgeIoResponse Fail(ushort errorCode) =>
        new(false, errorCode, 0, ReadOnlyMemory<byte>.Empty);
}

/// <summary>
/// Edge-tile hardware I/O actor interface participating in universal capability-based actor messaging.
/// </summary>
public interface IEdgeTileActor
{
    uint ActorId { get; }

    ushort EdgeTileId { get; }

    string Name { get; }

    EdgeIoResponse HandleMessage(EdgeIoRequest request);
}

/// <summary>
/// Optional extension implemented by DMA-capable edge-tile actors so deterministic <c>IoReply</c>
/// replay applies recorded payload bytes directly into target <c>BufferCap</c>s without invoking
/// non-deterministic live hardware backends.
/// </summary>
public interface IReplayableEdgeTileActor : IEdgeTileActor
{
    void ApplyRecordedReply(EdgeIoRequest request, EdgeIoResponse recordedResponse);
}
