using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Observability;

namespace Hermjoll.NativeDesktop;

/// <summary>
/// Canonical binary codec for hardware-level <see cref="ReplayLog"/> persistence
/// (<c>--record-replay</c> / <c>--replay</c>, SPEC-OS-NATIVE-BOOT Section 3.2).
/// Pure hardware observability serialization with SHA-256 integrity verification and zero OS semantics.
/// </summary>
public static class NativeReplayCodec
{
    public const uint Magic = 0x4C50_5248u; // "HRPL"
    public const uint Version = 1u;
    private const int HeaderSize = 16;
    private const int MergeChoiceByteSize = 48;
    private const int IoReplyHeaderSize = 28;
    private const int TrailingDigestSize = 32;
    private const int MaxEntries = 10_000_000;
    private const int MaxPayloadBytes = 64 * 1024 * 1024;

    public static byte[] Encode(ReplayLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var merges = log.MergeChoices.IsDefault ? [] : log.MergeChoices;
        var replies = log.IoReplies.IsDefault ? [] : log.IoReplies;

        using var ms = new MemoryStream();
        Span<byte> hdr = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], Version);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..12], (uint)merges.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[12..16], (uint)replies.Length);
        ms.Write(hdr);

        Span<byte> mergeRec = stackalloc byte[MergeChoiceByteSize];
        foreach (var m in merges)
        {
            mergeRec.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(mergeRec[0..4], m.ActorId);
            BinaryPrimitives.WriteUInt64LittleEndian(mergeRec[4..12], m.Sequence);
            BinaryPrimitives.WriteUInt32LittleEndian(mergeRec[12..16], m.SenderId);
            m.MessageHash.WriteTo(mergeRec[16..48]);
            ms.Write(mergeRec);
        }

        Span<byte> ioRec = stackalloc byte[IoReplyHeaderSize];
        foreach (var r in replies)
        {
            ioRec.Clear();
            BinaryPrimitives.WriteUInt16LittleEndian(ioRec[0..2], r.EdgeTileId);
            byte flags = 0;
            if (r.Succeeded)
            {
                flags |= 1;
            }

            if (r.HasExplicitScalar)
            {
                flags |= 2;
            }

            ioRec[2] = flags;
            BinaryPrimitives.WriteUInt16LittleEndian(ioRec[4..6], r.ErrorCode);
            BinaryPrimitives.WriteUInt64LittleEndian(ioRec[8..16], r.RequestSequence);
            BinaryPrimitives.WriteUInt64LittleEndian(ioRec[16..24], r.ScalarResult);
            BinaryPrimitives.WriteUInt32LittleEndian(ioRec[24..28], (uint)r.PayloadBytes.Length);
            ms.Write(ioRec);
            if (!r.PayloadBytes.IsEmpty)
            {
                ms.Write(r.PayloadBytes.Span);
            }
        }

        var bodyLen = (int)ms.Length;
        Span<byte> digest = stackalloc byte[TrailingDigestSize];
        var rawBody = ms.GetBuffer().AsSpan(0, bodyLen);
        SHA256.HashData(rawBody, digest);
        ms.Write(digest);
        return ms.ToArray();
    }

    public static ReplayLog Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize + TrailingDigestSize)
        {
            throw new InvalidDataException($"Replay log is truncated ({data.Length} bytes).");
        }

        var bodyLen = data.Length - TrailingDigestSize;
        var body = data[..bodyLen];
        var storedDigest = data[bodyLen..];
        Span<byte> computedDigest = stackalloc byte[TrailingDigestSize];
        SHA256.HashData(body, computedDigest);
        if (!CryptographicOperations.FixedTimeEquals(storedDigest, computedDigest))
        {
            throw new InvalidDataException("Replay log SHA-256 integrity verification failed.");
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        var version = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
        if (magic != Magic || version != Version)
        {
            throw new InvalidDataException($"Unsupported replay log header (magic=0x{magic:X8}, version={version}).");
        }

        var mergeCount = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
        var replyCount = BinaryPrimitives.ReadUInt32LittleEndian(body[12..16]);
        if (mergeCount > MaxEntries || replyCount > MaxEntries)
        {
            throw new InvalidDataException("Replay log entry count exceeds safety limits.");
        }

        var cursor = HeaderSize;
        if ((ulong)mergeCount * MergeChoiceByteSize > (ulong)(bodyLen - cursor))
        {
            throw new InvalidDataException("Replay log MergeChoice count exceeds payload bounds.");
        }

        var merges = ImmutableArray.CreateBuilder<MergeChoice>((int)mergeCount);
        for (uint i = 0; i < mergeCount; i++)
        {
            if (cursor + MergeChoiceByteSize > bodyLen)
            {
                throw new InvalidDataException("Replay log truncated inside MergeChoice records.");
            }

            var rec = body.Slice(cursor, MergeChoiceByteSize);
            var actorId = BinaryPrimitives.ReadUInt32LittleEndian(rec[0..4]);
            var seq = BinaryPrimitives.ReadUInt64LittleEndian(rec[4..12]);
            var senderId = BinaryPrimitives.ReadUInt32LittleEndian(rec[12..16]);
            var hash = ContentHash.FromBytes(rec[16..48]);
            merges.Add(new MergeChoice(actorId, seq, senderId, hash));
            cursor += MergeChoiceByteSize;
        }

        if ((ulong)replyCount * IoReplyHeaderSize > (ulong)(bodyLen - cursor))
        {
            throw new InvalidDataException("Replay log IoReply count exceeds payload bounds.");
        }

        var replies = ImmutableArray.CreateBuilder<IoReply>((int)replyCount);
        for (uint i = 0; i < replyCount; i++)
        {
            if (cursor + IoReplyHeaderSize > bodyLen)
            {
                throw new InvalidDataException("Replay log truncated inside IoReply header.");
            }

            var rec = body.Slice(cursor, IoReplyHeaderSize);
            var edgeTileId = BinaryPrimitives.ReadUInt16LittleEndian(rec[0..2]);
            var flags = rec[2];
            if ((flags & ~3) != 0 || rec[3] != 0 || rec[6] != 0 || rec[7] != 0)
            {
                throw new InvalidDataException("Replay log contains non-zero reserved IoReply flags.");
            }

            var errorCode = BinaryPrimitives.ReadUInt16LittleEndian(rec[4..6]);
            var reqSeq = BinaryPrimitives.ReadUInt64LittleEndian(rec[8..16]);
            var scalar = BinaryPrimitives.ReadUInt64LittleEndian(rec[16..24]);
            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(rec[24..28]);
            cursor += IoReplyHeaderSize;

            if (payloadLen > MaxPayloadBytes || (ulong)cursor + payloadLen > (ulong)bodyLen)
            {
                throw new InvalidDataException("Replay log IoReply payload exceeds bounds.");
            }

            ReadOnlyMemory<byte> payload = payloadLen > 0
                ? body.Slice(cursor, (int)payloadLen).ToArray()
                : ReadOnlyMemory<byte>.Empty;
            cursor += (int)payloadLen;

            replies.Add(new IoReply(
                EdgeTileId: edgeTileId,
                RequestSequence: reqSeq,
                PayloadBytes: payload,
                Succeeded: (flags & 1) != 0,
                ErrorCode: errorCode,
                ScalarResult: scalar,
                HasExplicitScalar: (flags & 2) != 0));
        }

        if (cursor != bodyLen)
        {
            throw new InvalidDataException($"Replay log contains {bodyLen - cursor} trailing unexpected bytes.");
        }

        return new ReplayLog(merges.MoveToImmutable(), replies.MoveToImmutable());
    }

    public static void SaveToFile(string path, ReplayLog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllBytes(full, Encode(log));
    }

    public static ReplayLog LoadFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Replay log file not found: '{path}'.", path);
        }

        return Decode(File.ReadAllBytes(path));
    }
}
