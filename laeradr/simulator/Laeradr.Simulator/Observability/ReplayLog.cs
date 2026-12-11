using System.Collections.Immutable;
using Laeradr.Isa.Model;

namespace Laeradr.Simulator.Observability;

/// <summary>
/// Records the exact order in which a hardware MERGE mailbox accepted a concurrent incoming message.
/// </summary>
public readonly record struct MergeChoice(
    uint ActorId,
    ulong Sequence,
    uint SenderId,
    ContentHash MessageHash);

/// <summary>
/// Records an external response returned by an edge I/O tile.
/// </summary>
public readonly record struct IoReply(
    ushort EdgeTileId,
    ulong RequestSequence,
    ReadOnlyMemory<byte> PayloadBytes,
    bool Succeeded = true,
    ushort ErrorCode = 0,
    ulong ScalarResult = 0,
    bool HasExplicitScalar = false);

/// <summary>
/// Immutable deterministic replay log containing only the two non-deterministic event streams:
/// MERGE mailbox choices and edge-tile I/O replies.
/// </summary>
public sealed record ReplayLog(
    ImmutableArray<MergeChoice> MergeChoices,
    ImmutableArray<IoReply> IoReplies)
{
    public static ReplayLog Empty { get; } = new([], []);
}

/// <summary>
/// Mutable recorder accumulating <see cref="MergeChoice"/> and <see cref="IoReply"/> events during execution.
/// </summary>
public sealed class ReplayRecorder
{
    private readonly List<MergeChoice> _mergeChoices = [];
    private readonly List<IoReply> _ioReplies = [];

    public int MergeChoiceCount => _mergeChoices.Count;

    public int IoReplyCount => _ioReplies.Count;

    public void RecordMergeChoice(uint actorId, ulong sequence, uint senderId, ContentHash messageHash) =>
        _mergeChoices.Add(new MergeChoice(actorId, sequence, senderId, messageHash));

    public void RecordIoReply(
        ushort edgeTileId,
        ulong requestSequence,
        ReadOnlySpan<byte> payloadBytes,
        bool succeeded = true,
        ushort errorCode = 0,
        ulong scalarResult = 0,
        bool hasExplicitScalar = false)
    {
        var copy = payloadBytes.IsEmpty ? ReadOnlyMemory<byte>.Empty : payloadBytes.ToArray();
        _ioReplies.Add(new IoReply(edgeTileId, requestSequence, copy, succeeded, errorCode, scalarResult, hasExplicitScalar));
    }

    public ReplayLog ToReplayLog() =>
        new([.. _mergeChoices], [.. _ioReplies]);
}

/// <summary>
/// Replays recorded <see cref="MergeChoice"/> and <see cref="IoReply"/> events deterministically across any tile count.
/// </summary>
public sealed class ReplayPlayer
{
    private readonly Dictionary<(uint ActorId, ulong Sequence), MergeChoice> _mergeByKey = [];
    private readonly Dictionary<(ushort EdgeTileId, ulong RequestSequence), IoReply> _ioByKey = [];

    public ReplayPlayer(ReplayLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        SourceLog = log;

        if (!log.MergeChoices.IsDefault)
        {
            foreach (var choice in log.MergeChoices)
            {
                _mergeByKey[(choice.ActorId, choice.Sequence)] = choice;
            }
        }

        if (!log.IoReplies.IsDefault)
        {
            foreach (var reply in log.IoReplies)
            {
                _ioByKey[(reply.EdgeTileId, reply.RequestSequence)] = reply;
            }
        }
    }

    public ReplayLog SourceLog { get; }

    public bool TryGetMergeChoice(uint actorId, ulong sequence, out MergeChoice choice) =>
        _mergeByKey.TryGetValue((actorId, sequence), out choice);

    public bool TryGetIoReply(ushort edgeTileId, ulong requestSequence, out IoReply reply) =>
        _ioByKey.TryGetValue((edgeTileId, requestSequence), out reply);
}
