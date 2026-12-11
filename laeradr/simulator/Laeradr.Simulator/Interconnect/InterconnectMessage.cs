using Laeradr.Isa.Model;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Interconnect;

public enum InterconnectMessageKind
{
    Interact = 0,
    SendMsg = 1,
    Migrate = 2,
    StealReq = 3,
    MergeReq = 4,
}

/// <summary>
/// Cross-tile interconnect message routed over the 2D mesh (no cache coherence, message-passing only).
/// </summary>
public sealed class InterconnectMessage
{
    public InterconnectMessage(
        InterconnectMessageKind kind,
        ushort sourceTileId,
        ushort targetTileId,
        ulong sequence)
    {
        Kind = kind;
        SourceTileId = sourceTileId;
        TargetTileId = targetTileId;
        Sequence = sequence;
    }

    public InterconnectMessageKind Kind { get; }

    public ushort SourceTileId { get; }

    public ushort TargetTileId { get; internal set; }

    public ulong Sequence { get; }

    public int RemainingDelaySteps { get; internal set; }

    // INTERACT payload: ships an active node across a PROXY wire.
    public ProxyAddress TargetProxy { get; set; }

    public NodeSlot ShippedSlot { get; init; }

    public ReadOnlyMemory<byte> ShippedChunkData { get; init; }

    public ProxyAddress? ShippedAux0Proxy { get; init; }

    public ProxyAddress? ShippedAux1Proxy { get; init; }

    public uint ShippedRefTarget { get; init; }

    public ushort ShippedRefBundleId { get; init; }

    public NodeSlot? ShippedCurriedOperand { get; init; }

    public ReadOnlyMemory<byte> ShippedCurriedChunkData { get; init; }

    // Structured EdgeIoResponse reply payload (delivered directly to sender's Later[T] proxy).
    public bool ReplyStructured { get; init; }

    public uint ReplyStatusCode { get; init; }

    public ulong ReplyScalarResult { get; init; }

    public ReadOnlyMemory<byte> ReplyPayloadBytes { get; init; }

    // SEND_MSG payload: delivers an actor message to a target actor's MERGE mailbox or edge I/O actor.
    public uint TargetActorId { get; init; }

    public uint SenderActorId { get; init; }

    public uint CapabilityGeneration { get; init; }

    public CapPermissions CapabilityPermissions { get; init; }

    public ulong CommandOrTag { get; init; }

    public ulong Argument { get; init; }

    public ReadOnlyMemory<byte> MessagePayloadBytes { get; init; }

    public ProxyAddress ReplyTarget { get; init; }

    public bool HasReplyTarget { get; init; }

    public bool StructuredReply { get; init; }

    // MIGRATE / MERGE_REQ payload: moves a whole region image to another tile.
    public byte RegionId { get; init; }

    public RegionImage? MigratedRegion { get; init; }

    // STEAL_REQ payload: idle tile requesting a seam from a busy neighbor.
    public ushort RequesterTileId { get; init; }
}
