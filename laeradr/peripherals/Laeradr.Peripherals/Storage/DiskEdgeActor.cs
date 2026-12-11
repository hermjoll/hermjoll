using System.Buffers.Binary;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Storage;

/// <summary>
/// Normative command opcodes for <see cref="DiskEdgeActor"/> (<c>DeviceKind.LocalStorage = 0x0006</c>).
/// </summary>
public static class DiskCommandIds
{
    public const ulong GetDiskInfo = 0x0500;
    public const ulong ReadBlocks = 0x0501;
    public const ulong WriteBlocks = 0x0502;
    public const ulong FlushBarrier = 0x0503;
    public const ulong TrimBlocks = 0x0504;
    public const ulong AllocBuffer = 0x0505;
    public const ulong FreeBuffer = 0x0506;
}

[Flags]
public enum DiskFeatures
{
    None = 0,
    ReadOnly = 1 << 0,
    FileBacked = 1 << 1,
    SupportsTrim = 1 << 2,
    SupportsFlushBarrier = 1 << 3,
}

/// <summary>
/// 32-byte little-endian descriptor returned by <see cref="DiskCommandIds.GetDiskInfo"/>.
/// </summary>
public readonly record struct DiskInfo(
    uint BlockSize,
    ulong BlockCount,
    ulong CapacityBytes,
    DiskFeatures Features,
    ulong FlushGeneration)
{
    public const int ByteSize = 32;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), BlockSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)Features);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), BlockCount);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16, 8), CapacityBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24, 8), FlushGeneration);
        return bytes;
    }

    public static DiskInfo Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"DiskInfo requires at least {ByteSize} bytes.", nameof(source));
        }

        return new DiskInfo(
            BlockSize: BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            Features: (DiskFeatures)BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            BlockCount: BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            CapacityBytes: BinaryPrimitives.ReadUInt64LittleEndian(source[16..24]),
            FlushGeneration: BinaryPrimitives.ReadUInt64LittleEndian(source[24..32]));
    }
}

/// <summary>
/// 48-byte little-endian DMA request payload for <see cref="DiskCommandIds.ReadBlocks"/> and <see cref="DiskCommandIds.WriteBlocks"/>.
/// </summary>
public readonly record struct DiskBlockIoRequest(
    BufferCap Buffer,
    ulong StartBlock,
    uint BlockCount,
    uint BufferOffset = 0)
{
    public const int ByteSize = BufferCap.ByteSize + 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Buffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        var tail = bytes.AsSpan(BufferCap.ByteSize);
        BinaryPrimitives.WriteUInt64LittleEndian(tail[0..8], StartBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[8..12], BlockCount);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[12..16], BufferOffset);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out DiskBlockIoRequest request)
    {
        if (source.Length < ByteSize || !BufferCap.TryReadFrom(source, out var cap))
        {
            request = default;
            return false;
        }

        var tail = source[BufferCap.ByteSize..];
        request = new DiskBlockIoRequest(
            cap,
            BinaryPrimitives.ReadUInt64LittleEndian(tail[0..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(tail[8..12]),
            BinaryPrimitives.ReadUInt32LittleEndian(tail[12..16]));
        return true;
    }
}

/// <summary>
/// 16-byte little-endian request payload for <see cref="DiskCommandIds.TrimBlocks"/>.
/// </summary>
public readonly record struct DiskTrimRequest(ulong StartBlock, uint BlockCount)
{
    public const int ByteSize = 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), StartBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), BlockCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), 0);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out DiskTrimRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        request = new DiskTrimRequest(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]));
        return true;
    }
}

/// <summary>
/// Capability-gated raw 4 KiB block storage edge-tile actor (<c>DeviceKind.LocalStorage = 0x0006</c>, ADR-002 Section 3.3).
/// Supports fast in-memory virtual disks and crash-safe host <c>.hdsk</c> file-backed disk images over <see cref="BufferCap"/> DMA.
/// </summary>
public sealed class DiskEdgeActor : IPeripheralEdgeActor, IReplayableEdgeTileActor, IDisposable
{
    public const uint BlockSize = 4096;
    public const ulong DefaultMaxBufferBytes = 32UL * 1024 * 1024;
    private static readonly byte[] ZeroBlock = new byte[BlockSize];

    private readonly Lock _ioLock = new();
    private readonly BufferCapTable _buffers;
    private readonly byte[]? _memoryImage;
    private readonly FileStream? _fileStream;
    private readonly ulong _blockCount;
    private readonly bool _isReadOnly;
    private ulong _flushGeneration;
    private bool _disposed;

    public DiskEdgeActor(
        uint actorId,
        BufferCapTable buffers,
        ulong blockCount = 1024,
        ushort edgeTileId = 0,
        string name = "PrimaryDisk",
        bool readOnly = false,
        ulong maxBufferBytes = DefaultMaxBufferBytes,
        bool isHotPluggable = false)
    {
        ArgumentNullException.ThrowIfNull(buffers);
        ArgumentOutOfRangeException.ThrowIfEqual(blockCount, 0UL);
        var capacityBytes = checked(blockCount * BlockSize);
        if (capacityBytes > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(blockCount), "In-memory virtual disk exceeds 2 GiB; use OpenFile for larger images.");
        }

        ActorId = actorId;
        EdgeTileId = edgeTileId;
        Name = name;
        _buffers = buffers;
        _blockCount = blockCount;
        _isReadOnly = readOnly;
        MaxBufferBytes = maxBufferBytes;
        IsHotPluggable = isHotPluggable;
        _memoryImage = new byte[(int)capacityBytes];
        Features = (readOnly ? DiskFeatures.ReadOnly : DiskFeatures.None) | DiskFeatures.SupportsTrim | DiskFeatures.SupportsFlushBarrier;
    }

    private DiskEdgeActor(
        uint actorId,
        BufferCapTable buffers,
        FileStream fileStream,
        ulong blockCount,
        ushort edgeTileId,
        string name,
        bool readOnly,
        ulong maxBufferBytes,
        bool isHotPluggable)
    {
        ActorId = actorId;
        EdgeTileId = edgeTileId;
        Name = name;
        _buffers = buffers;
        _fileStream = fileStream;
        _blockCount = blockCount;
        _isReadOnly = readOnly;
        MaxBufferBytes = maxBufferBytes;
        IsHotPluggable = isHotPluggable;
        Features = DiskFeatures.FileBacked
            | DiskFeatures.SupportsTrim
            | DiskFeatures.SupportsFlushBarrier
            | (readOnly ? DiskFeatures.ReadOnly : DiskFeatures.None);
    }

    /// <summary>
    /// Opens or creates a raw host <c>.hdsk</c> disk image file sized to <c>blockCount * 4096</c> bytes.
    /// </summary>
    public static DiskEdgeActor OpenFile(
        uint actorId,
        BufferCapTable buffers,
        string filePath,
        ulong blockCount = 4096,
        ushort edgeTileId = 0,
        string name = "HostDisk",
        bool readOnly = false,
        ulong maxBufferBytes = DefaultMaxBufferBytes,
        bool isHotPluggable = false)
    {
        ArgumentNullException.ThrowIfNull(buffers);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentOutOfRangeException.ThrowIfEqual(blockCount, 0UL);

        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var access = readOnly ? FileAccess.Read : FileAccess.ReadWrite;
        var mode = readOnly ? FileMode.Open : FileMode.OpenOrCreate;
        var stream = new FileStream(filePath, mode, access, FileShare.None, bufferSize: (int)BlockSize, FileOptions.RandomAccess);
        try
        {
            var requiredBytes = checked((long)(blockCount * BlockSize));
            if (!readOnly && stream.Length < requiredBytes)
            {
                stream.SetLength(requiredBytes);
                stream.Flush(flushToDisk: true);
            }
            else if (readOnly && stream.Length < BlockSize)
            {
                throw new InvalidOperationException($"Disk image '{filePath}' is smaller than one 4 KiB block.");
            }

            var actualBlocks = (ulong)(stream.Length / BlockSize);
            return new DiskEdgeActor(actorId, buffers, stream, actualBlocks, edgeTileId, name, readOnly, maxBufferBytes, isHotPluggable);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name { get; }

    public DeviceKind DeviceKind => DeviceKind.LocalStorage;

    public DiskFeatures Features { get; }

    public uint DescriptorFlags => (uint)Features;

    public bool IsHotPluggable { get; }

    public uint Revision => 1;

    public ulong MaxBufferBytes { get; }

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Unclaimed;

    public ulong BlockCount => _blockCount;

    public ulong CapacityBytes => _blockCount * BlockSize;

    public ulong FlushGeneration
    {
        get
        {
            lock (_ioLock)
            {
                return _flushGeneration;
            }
        }
    }

    public ulong TotalBlocksRead { get; private set; }

    public ulong TotalBlocksWritten { get; private set; }

    public ulong TotalBlocksTrimmed { get; private set; }

    /// <summary>
    /// Optional deterministic fault-injection hook simulating hardware I/O error or sudden power loss
    /// on writes/flushes during crash-recovery testing.
    /// </summary>
    public ushort? SimulatedIoErrorCode { get; set; }

    public void ApplyRecordedReply(EdgeIoRequest request, EdgeIoResponse recordedResponse)
    {
        if (request.CommandOrTag is DiskCommandIds.AllocBuffer or DiskCommandIds.FreeBuffer)
        {
            _ = HandleMessage(request);
            return;
        }

        if (request.CommandOrTag != DiskCommandIds.ReadBlocks || !recordedResponse.Succeeded)
        {
            return;
        }

        if (!DiskBlockIoRequest.TryDecode(request.Payload.Span, out var req)
            || !ValidateBlockRange(req.StartBlock, req.BlockCount, out var byteCount))
        {
            return;
        }

        var len = (int)byteCount;
        var recordedSpan = recordedResponse.PayloadBytes.Span;
        if (recordedSpan.Length < BufferCap.ByteSize + len)
        {
            return;
        }

        if (!_buffers.TryTransferToDevice(req.Buffer, ActorId, CapPermissions.Write, out var backingArray, out _))
        {
            return;
        }

        try
        {
            var dstOffset = (int)req.BufferOffset;
            if ((long)dstOffset + len <= backingArray.Length)
            {
                recordedSpan.Slice(BufferCap.ByteSize, len).CopyTo(backingArray.AsSpan(dstOffset, len));
            }
        }
        finally
        {
            _buffers.TryReturnToCompute(req.Buffer, out _);
        }
    }

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback)
    {
        // Block storage is request/response DMA; no unsolicited event stream in v1.
    }

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        DiskCommandIds.GetDiskInfo => CapPermissions.Send | CapPermissions.Read,
        DiskCommandIds.ReadBlocks => CapPermissions.Send | CapPermissions.Read,
        DiskCommandIds.WriteBlocks => CapPermissions.Send | CapPermissions.Write,
        DiskCommandIds.FlushBarrier => CapPermissions.Send | CapPermissions.Write,
        DiskCommandIds.TrimBlocks => CapPermissions.Send | CapPermissions.Write,
        DiskCommandIds.AllocBuffer => CapPermissions.Send | CapPermissions.Write,
        DiskCommandIds.FreeBuffer => CapPermissions.Send | CapPermissions.Write,
        _ => null,
    };

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        lock (_ioLock)
        {
            if (_disposed)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.DeviceDisconnected);
            }

            if (SimulatedIoErrorCode is ushort injectedErr && request.CommandOrTag != DiskCommandIds.GetDiskInfo)
            {
                return EdgeIoResponse.Fail(injectedErr);
            }

            return request.CommandOrTag switch
            {
                DiskCommandIds.GetDiskInfo => HandleGetDiskInfo(),
                DiskCommandIds.ReadBlocks => HandleReadBlocks(request.Payload.Span),
                DiskCommandIds.WriteBlocks => HandleWriteBlocks(request.Payload.Span),
                DiskCommandIds.FlushBarrier => HandleFlushBarrier(),
                DiskCommandIds.TrimBlocks => HandleTrimBlocks(request.Payload.Span),
                DiskCommandIds.AllocBuffer => HandleAllocBuffer(request.Argument),
                DiskCommandIds.FreeBuffer => HandleFreeBuffer(request.Payload.Span),
                _ => EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation),
            };
        }
    }

    public void ResetDevice(ushort abortErrorCode)
    {
        lock (_ioLock)
        {
            if (!_disposed && _fileStream is not null && !_isReadOnly)
            {
                _fileStream.Flush(flushToDisk: true);
            }

            _buffers.ReclaimAllForDevice(ActorId);
        }
    }

    public void Dispose()
    {
        lock (_ioLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_fileStream is not null)
            {
                if (!_isReadOnly)
                {
                    _fileStream.Flush(flushToDisk: true);
                }

                _fileStream.Dispose();
            }
        }
    }

    private EdgeIoResponse HandleGetDiskInfo()
    {
        var info = new DiskInfo(BlockSize, _blockCount, CapacityBytes, Features, _flushGeneration);
        return EdgeIoResponse.OkScalar(_blockCount, info.Encode());
    }

    private EdgeIoResponse HandleAllocBuffer(ulong requestedBytes)
    {
        if (!_buffers.TryAllocate(
                ActorId,
                requestedBytes,
                CapPermissions.Read | CapPermissions.Write,
                MaxBufferBytes,
                out var cap,
                out var err))
        {
            return EdgeIoResponse.Fail(err);
        }

        return EdgeIoResponse.OkScalar(cap.BufferId, cap.ToBytes());
    }

    private EdgeIoResponse HandleFreeBuffer(ReadOnlySpan<byte> payload)
    {
        if (!BufferCap.TryReadFrom(payload, out var cap))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!_buffers.TryFree(cap, ActorId, out var err))
        {
            return EdgeIoResponse.Fail(err);
        }

        return EdgeIoResponse.OkScalar(0);
    }

    private EdgeIoResponse HandleReadBlocks(ReadOnlySpan<byte> payload)
    {
        if (!DiskBlockIoRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!ValidateBlockRange(req.StartBlock, req.BlockCount, out var byteCount))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if ((req.Buffer.Permissions & CapPermissions.Write) == 0)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        if ((ulong)req.BufferOffset + byteCount > req.Buffer.ByteLength)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
        }

        if (!_buffers.TryTransferToDevice(req.Buffer, ActorId, CapPermissions.Write, out var backingArray, out var transferErr))
        {
            return EdgeIoResponse.Fail(transferErr);
        }

        try
        {
            var dstOffset = (int)req.BufferOffset;
            var len = (int)byteCount;
            if ((long)dstOffset + len > backingArray.Length)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            var diskOffset = (long)(req.StartBlock * BlockSize);
            if (_memoryImage is not null)
            {
                _memoryImage.AsSpan((int)diskOffset, len).CopyTo(backingArray.AsSpan(dstOffset, len));
            }
            else if (_fileStream is not null)
            {
                _fileStream.Seek(diskOffset, SeekOrigin.Begin);
                var readTotal = 0;
                while (readTotal < len)
                {
                    var n = _fileStream.Read(backingArray, dstOffset + readTotal, len - readTotal);
                    if (n == 0)
                    {
                        backingArray.AsSpan(dstOffset + readTotal, len - readTotal).Clear();
                        break;
                    }

                    readTotal += n;
                }
            }

            TotalBlocksRead += req.BlockCount;
            var replyPayload = new byte[BufferCap.ByteSize + len];
            req.Buffer.WriteTo(replyPayload.AsSpan(0, BufferCap.ByteSize));
            backingArray.AsSpan(dstOffset, len).CopyTo(replyPayload.AsSpan(BufferCap.ByteSize, len));
            return EdgeIoResponse.OkScalar(byteCount, replyPayload);
        }
        finally
        {
            _buffers.TryReturnToCompute(req.Buffer, out _);
        }
    }

    private EdgeIoResponse HandleWriteBlocks(ReadOnlySpan<byte> payload)
    {
        if (_isReadOnly)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        if (!DiskBlockIoRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!ValidateBlockRange(req.StartBlock, req.BlockCount, out var byteCount))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if ((req.Buffer.Permissions & CapPermissions.Read) == 0)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        if ((ulong)req.BufferOffset + byteCount > req.Buffer.ByteLength)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
        }

        if (!_buffers.TryTransferToDevice(req.Buffer, ActorId, CapPermissions.Read, out var backingArray, out var transferErr))
        {
            return EdgeIoResponse.Fail(transferErr);
        }

        try
        {
            var srcOffset = (int)req.BufferOffset;
            var len = (int)byteCount;
            if ((long)srcOffset + len > backingArray.Length)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            var diskOffset = (long)(req.StartBlock * BlockSize);
            if (_memoryImage is not null)
            {
                backingArray.AsSpan(srcOffset, len).CopyTo(_memoryImage.AsSpan((int)diskOffset, len));
            }
            else if (_fileStream is not null)
            {
                _fileStream.Seek(diskOffset, SeekOrigin.Begin);
                _fileStream.Write(backingArray, srcOffset, len);
            }

            TotalBlocksWritten += req.BlockCount;
            return EdgeIoResponse.OkScalar(byteCount, req.Buffer.ToBytes());
        }
        finally
        {
            _buffers.TryReturnToCompute(req.Buffer, out _);
        }
    }

    private EdgeIoResponse HandleFlushBarrier()
    {
        if (_isReadOnly)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        _fileStream?.Flush(flushToDisk: true);
        _flushGeneration++;
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, _flushGeneration);
        return EdgeIoResponse.OkScalar(_flushGeneration, bytes);
    }

    private EdgeIoResponse HandleTrimBlocks(ReadOnlySpan<byte> payload)
    {
        if (_isReadOnly)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        if (!DiskTrimRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!ValidateBlockRange(req.StartBlock, req.BlockCount, out var byteCount))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var diskOffset = (long)(req.StartBlock * BlockSize);
        if (_memoryImage is not null)
        {
            _memoryImage.AsSpan((int)diskOffset, (int)byteCount).Clear();
        }
        else if (_fileStream is not null)
        {
            _fileStream.Seek(diskOffset, SeekOrigin.Begin);
            for (uint b = 0; b < req.BlockCount; b++)
            {
                _fileStream.Write(ZeroBlock, 0, ZeroBlock.Length);
            }
        }

        TotalBlocksTrimmed += req.BlockCount;
        return EdgeIoResponse.OkScalar(req.BlockCount);
    }

    private bool ValidateBlockRange(ulong startBlock, uint blockCount, out ulong byteCount)
    {
        byteCount = 0;
        if (blockCount == 0 || startBlock >= _blockCount || blockCount > _blockCount - startBlock)
        {
            return false;
        }

        var totalBytes = (ulong)blockCount * BlockSize;
        if (totalBytes > int.MaxValue)
        {
            return false;
        }

        byteCount = totalBytes;
        return true;
    }
}
