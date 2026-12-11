using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Tile;

namespace Laeradr.Simulator.Scaled;

/// <summary>
/// Compact value-type outbound interconnect frame recorded into a tile-private <see cref="TileOutbox"/>
/// during parallel BSP Phase A with zero heap allocations in the steady state.
/// </summary>
internal struct OutboxFrame
{
    public InterconnectMessageKind Kind;
    public ushort SourceTileId;
    public ushort TargetTileId;
    public ulong LocalSeq;

    // INTERACT fields
    public ProxyAddress TargetProxy;
    public NodeSlot ShippedSlot;
    public int ChunkPayloadSlot;
    public int ChunkPayloadLength;
    public bool HasAux0Proxy;
    public ProxyAddress ShippedAux0Proxy;
    public bool HasAux1Proxy;
    public ProxyAddress ShippedAux1Proxy;
    public uint ShippedRefTarget;
    public ushort ShippedRefBundleId;
    public bool HasCurriedOperand;
    public NodeSlot ShippedCurriedOperand;
    public int CurriedChunkPayloadSlot;
    public int CurriedChunkPayloadLength;

    // SEND_MSG fields
    public uint TargetActorId;
    public uint SenderActorId;
    public uint CapabilityGeneration;
    public CapPermissions CapabilityPermissions;
    public ulong CommandOrTag;
    public ulong Argument;
    public byte[]? MessagePayloadBytes;
    public ProxyAddress ReplyTarget;
    public bool HasReplyTarget;
    public bool StructuredReply;
}

/// <summary>
/// Tile-private lock-free struct outbox + inline 64-byte chunk staging pool used during parallel BSP Phase A.
/// Drained in canonical ascending <c>(SourceTileId, LocalSeq)</c> order during Phase B with zero steady-state allocations.
/// </summary>
internal sealed class TileOutbox
{
    private OutboxFrame[] _frames;
    private int _count;
    private ulong _localSeq;

    // Pre-allocated flat 64-byte chunk staging buffer so INTERACT frames carrying CHUNK nodes allocate 0 B.
    private byte[] _chunkStaging;
    private int _chunkSlotCount;
    private int _chunkCapacity;

    public TileOutbox(int initialFrameCapacity = 256, int initialChunkCapacity = 32)
    {
        _frames = new OutboxFrame[Math.Max(16, initialFrameCapacity)];
        _chunkCapacity = Math.Max(8, initialChunkCapacity);
        _chunkStaging = new byte[_chunkCapacity * ChunkPool.ChunkSizeBytes];
    }

    public int Count => _count;

    public ReadOnlySpan<OutboxFrame> Frames => _frames.AsSpan(0, _count);

    public ulong NextLocalSeq() => _localSeq++;

    public int StageChunk(ReadOnlySpan<byte> data)
    {
        var slot = _chunkSlotCount;
        if (slot >= _chunkCapacity)
        {
            _chunkCapacity *= 2;
            Array.Resize(ref _chunkStaging, _chunkCapacity * ChunkPool.ChunkSizeBytes);
        }

        _chunkSlotCount++;
        var dest = _chunkStaging.AsSpan(slot * ChunkPool.ChunkSizeBytes, ChunkPool.ChunkSizeBytes);
        var copyLen = Math.Min(data.Length, ChunkPool.ChunkSizeBytes);
        data[..copyLen].CopyTo(dest);
        if (copyLen < ChunkPool.ChunkSizeBytes)
        {
            dest[copyLen..].Clear();
        }

        return slot;
    }

    public ReadOnlySpan<byte> GetStagedChunk(int slot, int length) =>
        _chunkStaging.AsSpan(slot * ChunkPool.ChunkSizeBytes, Math.Min(length, ChunkPool.ChunkSizeBytes));

    public void Add(in OutboxFrame frame)
    {
        if (_count == _frames.Length)
        {
            Array.Resize(ref _frames, _frames.Length * 2);
        }

        _frames[_count++] = frame;
    }

    public void Clear()
    {
        // Clear managed references on any SEND_MSG frames that carried heap byte[] payloads.
        for (var i = 0; i < _count; i++)
        {
            _frames[i].MessagePayloadBytes = null;
        }

        _count = 0;
        _chunkSlotCount = 0;
    }

    public void Reset()
    {
        Clear();
        _localSeq = 0;
    }
}
