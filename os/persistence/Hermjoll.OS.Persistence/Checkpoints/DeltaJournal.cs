using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.Persistence.DiskNet;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Observability;

namespace Hermjoll.OS.Persistence.Checkpoints;

/// <summary>
/// Kind of non-deterministic external event recorded inside an "HDLT" delta journal entry.
/// </summary>
public enum DeltaEntryKind
{
    None = 0,
    MergeChoice = 1,
    IoReply = 2,
    InboundMessage = 3,
}

/// <summary>
/// One decoded checksummed record from the bounded append-only "HDLT" delta journal.
/// </summary>
public sealed record DeltaJournalRecord(
    ulong CompartmentId,
    ulong LogSeq,
    DeltaEntryKind Kind,
    MergeChoice? MergeChoice = null,
    IoReply? IoReply = null,
    InFlightMessageRecord? InboundMessage = null);

/// <summary>
/// Result of scanning and recovering a checksummed "HDLT" delta journal after power loss.
/// </summary>
public sealed record DeltaRecoveryResult(
    ImmutableArray<DeltaJournalRecord> Records,
    ReplayLog ReplayLog,
    ReplayPlayer ReplayPlayer,
    ulong HighestLogSeq,
    int TornTailBytesTruncated);

/// <summary>
/// Bounded append-only checksummed "HDLT" (MergeChoice, IoReply, InboundMessage) delta journal
/// per SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 3.1.
/// Record layout: (len: u32, magic: "HDLT", compartment_id: u64, log_seq: u64, payload_bytes, crc32c: u32).
/// Supports safe torn-tail truncation on power-cut recovery, strict CRC32C &amp; monotonic log_seq
/// verification, configurable MaxBytes auto-checkpoint threshold, and TruncateUpTo(anchorSeq).
/// </summary>
public sealed class DeltaJournal
{
    public const int DefaultMaxBytes = 4 * 1024 * 1024;
    public const int MaxSinglePayloadBytes = 1024 * 1024;
    private const int FixedBodyHeaderBytes = 4 + 8 + 8; // magic(4) + compartment_id(8) + log_seq(8) = 20
    private const int RecordFramingOverhead = 4 + 4; // len(4) + crc32c(4)
    private static ReadOnlySpan<byte> Magic => "HDLT"u8;

    private readonly Lock _gate = new();
    private readonly string? _journalPath;
    private readonly IPersistenceFaultInjector _faultInjector;
    private readonly Dictionary<ulong, ulong> _lastSeqByCompartment = [];
    private byte[] _inMemoryBuffer = [];
    private int _inMemoryLength;
    private long _currentBytes;

    public DeltaJournal(
        string? journalPath = null,
        long maxBytes = DefaultMaxBytes,
        IPersistenceFaultInjector? faultInjector = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 64);

        _journalPath = journalPath;
        MaxBytes = maxBytes;
        _faultInjector = faultInjector ?? NullPersistenceFaultInjector.Instance;

        if (!string.IsNullOrWhiteSpace(_journalPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_journalPath));
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(_journalPath))
            {
                var initialBytes = File.ReadAllBytes(_journalPath);
                _currentBytes = initialBytes.Length;
                HydrateSequenceFloorsNonDestructivelyLocked(initialBytes);
            }
        }
    }

    /// <summary>
    /// Ensures subsequent appended log_seq values for <paramref name="compartmentId"/> stay strictly
    /// greater than <paramref name="minSeq"/> across checkpoint truncation and reboot recovery.
    /// </summary>
    public void SeedSequenceFloor(ulong compartmentId, ulong minSeq)
    {
        if (minSeq == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!_lastSeqByCompartment.TryGetValue(compartmentId, out var current) || minSeq > current)
            {
                _lastSeqByCompartment[compartmentId] = minSeq;
            }
        }
    }

    public string? JournalPath => _journalPath;

    public long MaxBytes { get; }

    public long CurrentBytes
    {
        get
        {
            lock (_gate)
            {
                return _currentBytes;
            }
        }
    }

    public bool ExceedsAutoCheckpointThreshold
    {
        get
        {
            lock (_gate)
            {
                return _currentBytes >= MaxBytes;
            }
        }
    }

    /// <summary>
    /// Optional callback invoked outside the lock whenever appending a record reaches or exceeds <see cref="MaxBytes"/>.
    /// </summary>
    public Action<ulong, long>? AutoCheckpointThresholdReached { get; set; }

    public ulong GetLastSequence(ulong compartmentId)
    {
        lock (_gate)
        {
            return _lastSeqByCompartment.TryGetValue(compartmentId, out var seq) ? seq : 0UL;
        }
    }

    public PersistenceResult<ulong> AppendMergeChoice(
        ulong compartmentId,
        MergeChoice choice,
        ulong? explicitLogSeq = null)
    {
        Span<byte> payload = stackalloc byte[1 + 4 + 8 + 4 + ContentHash.ByteLength];
        payload[0] = (byte)DeltaEntryKind.MergeChoice;
        BinaryPrimitives.WriteUInt32LittleEndian(payload[1..5], choice.ActorId);
        BinaryPrimitives.WriteUInt64LittleEndian(payload[5..13], choice.Sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[13..17], choice.SenderId);
        choice.MessageHash.WriteTo(payload[17..49]);

        return AppendRawPayload(compartmentId, payload, explicitLogSeq);
    }

    public PersistenceResult<ulong> AppendIoReply(
        ulong compartmentId,
        IoReply reply,
        ulong? explicitLogSeq = null)
    {
        var data = reply.PayloadBytes.Span;
        var payloadLen = 18 + data.Length;
        byte[]? rented = null;
        Span<byte> payload = payloadLen <= 512
            ? stackalloc byte[payloadLen]
            : (rented = ArrayPool<byte>.Shared.Rent(payloadLen)).AsSpan(0, payloadLen);

        try
        {
            payload[0] = (byte)DeltaEntryKind.IoReply;
            BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(1, 2), reply.EdgeTileId);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.Slice(3, 8), reply.RequestSequence);
            payload[11] = reply.Succeeded ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(12, 2), reply.ErrorCode);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.Slice(14, 4), (uint)data.Length);
            if (!data.IsEmpty)
            {
                data.CopyTo(payload[18..]);
            }

            return AppendRawPayload(compartmentId, payload, explicitLogSeq);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public PersistenceResult<ulong> AppendInboundMessage(
        ulong compartmentId,
        InFlightMessageRecord message,
        ulong? explicitLogSeq = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        var data = message.Payload.Span;
        var payload = new byte[1 + 8 + 8 + 8 + 8 + 4 + data.Length];
        payload[0] = (byte)DeltaEntryKind.InboundMessage;
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(1, 8), message.SenderCompartmentId);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(9, 8), message.TargetCompartmentId);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(17, 8), message.Opcode);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(25, 8), message.ClockTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(33, 4), (uint)data.Length);
        if (!data.IsEmpty)
        {
            data.CopyTo(payload.AsSpan(37));
        }

        return AppendRawPayload(compartmentId, payload, explicitLogSeq);
    }

    /// <summary>
    /// Scans the delta journal, verifying CRC32C and strictly monotonic per-compartment log_seq.
    /// Truncated trailing bytes from a mid-record power cut are safely ignored and truncated;
    /// complete records with tampered CRC32C, magic, or regressed log_seq fail with ERR(DeltaLogCorrupted).
    /// </summary>
    public PersistenceResult<DeltaRecoveryResult> ReadAndRecover(
        ulong? compartmentIdFilter = null,
        ulong afterSeq = 0,
        bool truncateTornTail = true)
    {
        var parsedAll = new List<DeltaJournalRecord>();
        var tornTailBytes = 0;

        // Hold _gate across the full read -> parse -> torn-tail truncate -> sequence-floor update critical section
        // so concurrent Append* calls can never race with torn-tail truncation!
        lock (_gate)
        {
            var rawBytes = ReadAllRawBytesLocked();
            var lastSeqByComp = new Dictionary<ulong, ulong>();
            var validOffset = 0;

            while (validOffset < rawBytes.Length)
            {
                if (rawBytes.Length - validOffset < 4)
                {
                    // Torn tail before even length prefix finished writing.
                    tornTailBytes = rawBytes.Length - validOffset;
                    break;
                }

                var bodyLen = BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(validOffset, 4));
                if (bodyLen < FixedBodyHeaderBytes + 1 || bodyLen > FixedBodyHeaderBytes + MaxSinglePayloadBytes)
                {
                    return PersistenceResult.Fail<DeltaRecoveryResult>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                var totalRecordLen = checked((int)bodyLen + RecordFramingOverhead);
                if (validOffset + totalRecordLen > rawBytes.Length)
                {
                    // Partial record at tail (abrupt power cut mid-HDLT write) -> safe torn-tail truncation!
                    tornTailBytes = rawBytes.Length - validOffset;
                    break;
                }

                var recordSpan = rawBytes.AsSpan(validOffset, totalRecordLen);
                if (!recordSpan[4..8].SequenceEqual(Magic))
                {
                    return PersistenceResult.Fail<DeltaRecoveryResult>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(recordSpan[(totalRecordLen - 4)..totalRecordLen]);
                var computedCrc = Crc32C.Compute(recordSpan[..(totalRecordLen - 4)]);
                if (expectedCrc != computedCrc)
                {
                    return PersistenceResult.Fail<DeltaRecoveryResult>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                var compId = BinaryPrimitives.ReadUInt64LittleEndian(recordSpan[8..16]);
                var logSeq = BinaryPrimitives.ReadUInt64LittleEndian(recordSpan[16..24]);
                if (logSeq == 0)
                {
                    return PersistenceResult.Fail<DeltaRecoveryResult>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                if (lastSeqByComp.TryGetValue(compId, out var prevSeq) && logSeq <= prevSeq)
                {
                    return PersistenceResult.Fail<DeltaRecoveryResult>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                var payloadSpan = recordSpan.Slice(24, (int)bodyLen - FixedBodyHeaderBytes);
                if (!TryDecodeEntryPayload(compId, logSeq, payloadSpan, out var decodedRecord))
                {
                    return PersistenceResult.Fail<DeltaRecoveryResult>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                lastSeqByComp[compId] = logSeq;
                parsedAll.Add(decodedRecord);
                validOffset += totalRecordLen;
            }

            if (truncateTornTail && tornTailBytes > 0)
            {
                TruncateRawLengthLocked(validOffset);
            }

            // Preserve any higher seeded sequence floor (e.g. after checkpoint TruncateUpTo + reboot).
            foreach (var (cid, seq) in lastSeqByComp)
            {
                if (!_lastSeqByCompartment.TryGetValue(cid, out var existingFloor) || seq > existingFloor)
                {
                    _lastSeqByCompartment[cid] = seq;
                }
            }
        }

        var filtered = ImmutableArray.CreateBuilder<DeltaJournalRecord>(parsedAll.Count);
        var merges = ImmutableArray.CreateBuilder<MergeChoice>();
        var replies = ImmutableArray.CreateBuilder<IoReply>();
        ulong highestSeq = 0;

        for (var i = 0; i < parsedAll.Count; i++)
        {
            var rec = parsedAll[i];
            if (compartmentIdFilter is ulong targetComp && rec.CompartmentId != targetComp)
            {
                continue;
            }

            if (rec.LogSeq > highestSeq)
            {
                highestSeq = rec.LogSeq;
            }

            if (rec.LogSeq <= afterSeq)
            {
                continue;
            }

            filtered.Add(rec);
            if (rec.MergeChoice is MergeChoice mc)
            {
                merges.Add(mc);
            }
            else if (rec.IoReply is IoReply io)
            {
                replies.Add(io);
            }
        }

        var replayLog = new ReplayLog(merges.ToImmutable(), replies.ToImmutable());
        var player = new ReplayPlayer(replayLog);
        return PersistenceResult.Ok(new DeltaRecoveryResult(
            filtered.ToImmutable(),
            replayLog,
            player,
            highestSeq,
            tornTailBytes));
    }

    /// <summary>
    /// Truncates superseded delta records for <paramref name="compartmentId"/> with log_seq &lt;= <paramref name="anchorSeq"/>
    /// while preserving all records for other compartments and any post-anchor records.
    /// </summary>
    public PersistenceResult<int> TruncateUpTo(ulong compartmentId, ulong anchorSeq)
    {
        lock (_gate)
        {
            var rawBytes = ReadAllRawBytesLocked();
            if (rawBytes.Length == 0)
            {
                return PersistenceResult.Ok(0);
            }

            using var kept = new MemoryStream(rawBytes.Length);
            var offset = 0;
            var removedCount = 0;

            while (offset + 4 <= rawBytes.Length)
            {
                var bodyLen = BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(offset, 4));
                if (bodyLen < FixedBodyHeaderBytes + 1 || bodyLen > FixedBodyHeaderBytes + MaxSinglePayloadBytes)
                {
                    return PersistenceResult.Fail<int>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                var totalLen = checked((int)bodyLen + RecordFramingOverhead);
                if (offset + totalLen > rawBytes.Length)
                {
                    // Stop cleanly at torn tail.
                    break;
                }

                var recordSpan = rawBytes.AsSpan(offset, totalLen);
                if (!recordSpan[4..8].SequenceEqual(Magic))
                {
                    return PersistenceResult.Fail<int>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(recordSpan[(totalLen - 4)..totalLen]);
                if (expectedCrc != Crc32C.Compute(recordSpan[..(totalLen - 4)]))
                {
                    return PersistenceResult.Fail<int>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                var recCompId = BinaryPrimitives.ReadUInt64LittleEndian(recordSpan[8..16]);
                var recSeq = BinaryPrimitives.ReadUInt64LittleEndian(recordSpan[16..24]);

                if (recCompId == compartmentId && recSeq <= anchorSeq)
                {
                    removedCount++;
                }
                else
                {
                    kept.Write(recordSpan);
                }

                offset += totalLen;
            }

            var rewritten = kept.ToArray();
            ReplaceRawBytesAtomicallyLocked(rewritten);
            return PersistenceResult.Ok(removedCount);
        }
    }

    /// <summary>
    /// Returns a copy of raw journal bytes (useful for low-level crash/corruption testing).
    /// </summary>
    public byte[] SnapshotRawBytes()
    {
        lock (_gate)
        {
            return ReadAllRawBytesLocked();
        }
    }

    /// <summary>
    /// Overwrites raw journal bytes directly (used by deterministic corruption and torn-tail tests).
    /// </summary>
    public void ReplaceRawBytesForTesting(ReadOnlySpan<byte> rawBytes)
    {
        lock (_gate)
        {
            ReplaceRawBytesAtomicallyLocked(rawBytes);
        }
    }

    private PersistenceResult<ulong> AppendRawPayload(
        ulong compartmentId,
        ReadOnlySpan<byte> payload,
        ulong? explicitLogSeq)
    {
        if (payload.IsEmpty || payload.Length > MaxSinglePayloadBytes)
        {
            return PersistenceResult.Fail<ulong>(PersistenceErrorCodes.DeltaLogCorrupted);
        }

        ulong assignedSeq;
        long bytesAfter;
        var hitThreshold = false;
        Action<ulong, long>? thresholdCallback;

        lock (_gate)
        {
            var prevSeq = _lastSeqByCompartment.TryGetValue(compartmentId, out var existing) ? existing : 0UL;
            assignedSeq = explicitLogSeq ?? (prevSeq + 1);
            if (assignedSeq == 0 || assignedSeq <= prevSeq)
            {
                return PersistenceResult.Fail<ulong>(PersistenceErrorCodes.DeltaLogCorrupted);
            }

            var bodyLen = FixedBodyHeaderBytes + payload.Length;
            var totalLen = bodyLen + RecordFramingOverhead;
            byte[]? rented = null;
            Span<byte> span = totalLen <= 512
                ? stackalloc byte[totalLen]
                : (rented = ArrayPool<byte>.Shared.Rent(totalLen)).AsSpan(0, totalLen);

            try
            {
                BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], (uint)bodyLen);
                Magic.CopyTo(span[4..8]);
                BinaryPrimitives.WriteUInt64LittleEndian(span[8..16], compartmentId);
                BinaryPrimitives.WriteUInt64LittleEndian(span[16..24], assignedSeq);
                payload.CopyTo(span.Slice(24, payload.Length));

                var crc = Crc32C.Compute(span[..(totalLen - 4)]);
                BinaryPrimitives.WriteUInt32LittleEndian(span[(totalLen - 4)..totalLen], crc);

                if (_faultInjector.InjectPowerCut(PowerCutPhase.DeltaJournalAppend))
                {
                    // Simulate abrupt power loss mid-HDLT record write: emit only truncated prefix (torn tail)!
                    var tornLen = Math.Max(6, totalLen / 2);
                    AppendRawBytesLocked(span[..tornLen]);
                    return PersistenceResult.Fail<ulong>(PersistenceErrorCodes.DeltaLogCorrupted);
                }

                AppendRawBytesLocked(span);
                _lastSeqByCompartment[compartmentId] = assignedSeq;
                bytesAfter = _currentBytes;
                hitThreshold = _currentBytes >= MaxBytes;
                thresholdCallback = AutoCheckpointThresholdReached;
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        if (hitThreshold && thresholdCallback is not null)
        {
            thresholdCallback(compartmentId, bytesAfter);
        }

        return PersistenceResult.Ok(assignedSeq);
    }

    private static bool TryDecodeEntryPayload(
        ulong compartmentId,
        ulong logSeq,
        ReadOnlySpan<byte> payload,
        out DeltaJournalRecord record)
    {
        record = default!;
        if (payload.IsEmpty)
        {
            return false;
        }

        var kind = (DeltaEntryKind)payload[0];
        switch (kind)
        {
            case DeltaEntryKind.MergeChoice:
                if (payload.Length != 49)
                {
                    return false;
                }

                var actorId = BinaryPrimitives.ReadUInt32LittleEndian(payload[1..5]);
                var seq = BinaryPrimitives.ReadUInt64LittleEndian(payload[5..13]);
                var senderId = BinaryPrimitives.ReadUInt32LittleEndian(payload[13..17]);
                var msgHash = ContentHash.FromBytes(payload[17..49]);
                record = new DeltaJournalRecord(
                    compartmentId,
                    logSeq,
                    kind,
                    MergeChoice: new MergeChoice(actorId, seq, senderId, msgHash));
                return true;

            case DeltaEntryKind.IoReply:
                if (payload.Length < 18)
                {
                    return false;
                }

                var edgeTileId = BinaryPrimitives.ReadUInt16LittleEndian(payload[1..3]);
                var reqSeq = BinaryPrimitives.ReadUInt64LittleEndian(payload[3..11]);
                var succeeded = payload[11] != 0;
                var errorCode = BinaryPrimitives.ReadUInt16LittleEndian(payload[12..14]);
                var ioDataLen = BinaryPrimitives.ReadUInt32LittleEndian(payload[14..18]);
                if (ioDataLen != (uint)(payload.Length - 18))
                {
                    return false;
                }

                var ioData = ioDataLen == 0 ? ReadOnlyMemory<byte>.Empty : payload[18..].ToArray();
                record = new DeltaJournalRecord(
                    compartmentId,
                    logSeq,
                    kind,
                    IoReply: new IoReply(edgeTileId, reqSeq, ioData, succeeded, errorCode));
                return true;

            case DeltaEntryKind.InboundMessage:
                if (payload.Length < 37)
                {
                    return false;
                }

                var senderComp = BinaryPrimitives.ReadUInt64LittleEndian(payload[1..9]);
                var targetComp = BinaryPrimitives.ReadUInt64LittleEndian(payload[9..17]);
                var opcode = BinaryPrimitives.ReadUInt64LittleEndian(payload[17..25]);
                var ticks = BinaryPrimitives.ReadUInt64LittleEndian(payload[25..33]);
                var msgLen = BinaryPrimitives.ReadUInt32LittleEndian(payload[33..37]);
                if (msgLen != (uint)(payload.Length - 37))
                {
                    return false;
                }

                var msgData = msgLen == 0 ? ReadOnlyMemory<byte>.Empty : payload[37..].ToArray();
                record = new DeltaJournalRecord(
                    compartmentId,
                    logSeq,
                    kind,
                    InboundMessage: new InFlightMessageRecord(senderComp, targetComp, opcode, ticks, msgData));
                return true;

            default:
                return false;
        }
    }

    private void HydrateSequenceFloorsNonDestructivelyLocked(byte[] rawBytes)
    {
        var offset = 0;
        while (offset + 4 <= rawBytes.Length)
        {
            var bodyLen = BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(offset, 4));
            if (bodyLen < FixedBodyHeaderBytes + 1 || bodyLen > FixedBodyHeaderBytes + MaxSinglePayloadBytes)
            {
                break;
            }

            var totalLen = checked((int)bodyLen + RecordFramingOverhead);
            if (offset + totalLen > rawBytes.Length)
            {
                break;
            }

            var recordSpan = rawBytes.AsSpan(offset, totalLen);
            if (!recordSpan[4..8].SequenceEqual(Magic))
            {
                break;
            }

            var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(recordSpan[(totalLen - 4)..totalLen]);
            if (expectedCrc != Crc32C.Compute(recordSpan[..(totalLen - 4)]))
            {
                break;
            }

            var compId = BinaryPrimitives.ReadUInt64LittleEndian(recordSpan[8..16]);
            var logSeq = BinaryPrimitives.ReadUInt64LittleEndian(recordSpan[16..24]);
            if (logSeq > 0 && (!_lastSeqByCompartment.TryGetValue(compId, out var cur) || logSeq > cur))
            {
                _lastSeqByCompartment[compId] = logSeq;
            }

            offset += totalLen;
        }
    }

    private void AppendRawBytesLocked(ReadOnlySpan<byte> data)
    {
        if (string.IsNullOrWhiteSpace(_journalPath))
        {
            var required = checked(_inMemoryLength + data.Length);
            if (required > _inMemoryBuffer.Length)
            {
                var nextCap = _inMemoryBuffer.Length == 0 ? 4096 : _inMemoryBuffer.Length * 2;
                while (nextCap < required)
                {
                    nextCap *= 2;
                }

                Array.Resize(ref _inMemoryBuffer, nextCap);
            }

            data.CopyTo(_inMemoryBuffer.AsSpan(_inMemoryLength));
            _inMemoryLength = required;
            _currentBytes = _inMemoryLength;
            return;
        }

        using var fs = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        fs.Write(data);
        fs.Flush(flushToDisk: true);
        _currentBytes = fs.Length;
    }

    private byte[] ReadAllRawBytesLocked()
    {
        if (string.IsNullOrWhiteSpace(_journalPath))
        {
            return _inMemoryLength == 0 ? [] : _inMemoryBuffer.AsSpan(0, _inMemoryLength).ToArray();
        }

        return File.Exists(_journalPath) ? File.ReadAllBytes(_journalPath) : [];
    }

    private void TruncateRawLengthLocked(int validLength)
    {
        if (string.IsNullOrWhiteSpace(_journalPath))
        {
            if (validLength < _inMemoryLength)
            {
                _inMemoryLength = validLength;
            }

            _currentBytes = _inMemoryLength;
            return;
        }

        if (File.Exists(_journalPath))
        {
            using var fs = new FileStream(_journalPath, FileMode.Open, FileAccess.Write, FileShare.Read);
            fs.SetLength(validLength);
            fs.Flush(flushToDisk: true);
            _currentBytes = validLength;
        }
    }

    private void ReplaceRawBytesAtomicallyLocked(ReadOnlySpan<byte> content)
    {
        if (string.IsNullOrWhiteSpace(_journalPath))
        {
            if (content.Length > _inMemoryBuffer.Length)
            {
                _inMemoryBuffer = new byte[Math.Max(4096, content.Length)];
            }

            content.CopyTo(_inMemoryBuffer);
            _inMemoryLength = content.Length;
            _currentBytes = _inMemoryLength;
            return;
        }

        var fullPath = Path.GetFullPath(_journalPath);
        var dir = Path.GetDirectoryName(fullPath)!;
        var tempPath = Path.Combine(dir, $".hdlt.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(content);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            _currentBytes = content.Length;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
