using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Storage;

/// <summary>
/// Normative command opcodes for <see cref="EntropyEdgeActor"/> (<c>DeviceKind.Entropy = 0x0005</c>).
/// </summary>
public static class EntropyCommandIds
{
    public const ulong GetEntropyInfo = 0x0580;
    public const ulong GetRandomBytes = 0x0581;
    public const ulong AllocBuffer = 0x0582;
    public const ulong FreeBuffer = 0x0583;
}

[Flags]
public enum EntropyFeatures
{
    None = 0,
    HardwareCsprng = 1 << 0,
    DeterministicSeededTest = 1 << 1,
}

/// <summary>
/// 16-byte little-endian descriptor returned by <see cref="EntropyCommandIds.GetEntropyInfo"/>.
/// </summary>
public readonly record struct EntropyInfo(
    uint MaxRequestBytes,
    EntropyFeatures Features,
    ulong TotalBytesGenerated)
{
    public const int ByteSize = 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), MaxRequestBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)Features);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), TotalBytesGenerated);
        return bytes;
    }

    public static EntropyInfo Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"EntropyInfo requires at least {ByteSize} bytes.", nameof(source));
        }

        return new EntropyInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            (EntropyFeatures)BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]));
    }
}

/// <summary>
/// 40-byte little-endian DMA request payload for <see cref="EntropyCommandIds.GetRandomBytes"/> into a <see cref="BufferCap"/>.
/// </summary>
public readonly record struct EntropyDmaRequest(BufferCap Buffer, uint ByteOffset, uint ByteCount)
{
    public const int ByteSize = BufferCap.ByteSize + 8;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Buffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        var tail = bytes.AsSpan(BufferCap.ByteSize);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[0..4], ByteOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[4..8], ByteCount);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out EntropyDmaRequest request)
    {
        if (source.Length < ByteSize || !BufferCap.TryReadFrom(source, out var cap))
        {
            request = default;
            return false;
        }

        var tail = source[BufferCap.ByteSize..];
        request = new EntropyDmaRequest(
            cap,
            BinaryPrimitives.ReadUInt32LittleEndian(tail[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(tail[4..8]));
        return true;
    }
}

/// <summary>
/// Hardware TRNG/CSPRNG edge-tile actor (<c>DeviceKind.Entropy = 0x0005</c>, ADR-002 Section 3.3).
/// Generates up to 4096 bytes per request (inline or via <see cref="BufferCap"/> DMA) backed by
/// <see cref="RandomNumberGenerator"/> (or a deterministic seed for reproducible unit tests),
/// strictly logged via <c>IoReply</c> for deterministic replay.
/// </summary>
public sealed class EntropyEdgeActor : IPeripheralEdgeActor, IReplayableEdgeTileActor
{
    public const uint MaxRequestBytes = 4096;
    public const ulong DefaultMaxBufferBytes = 1024UL * 1024;

    private readonly Lock _rngLock = new();
    private readonly BufferCapTable _buffers;
    private readonly bool _useSeededPrng;
    private ulong _s0;
    private ulong _s1;
    private ulong _s2;
    private ulong _s3;
    private ulong _totalBytesGenerated;

    public EntropyEdgeActor(
        uint actorId,
        BufferCapTable buffers,
        ushort edgeTileId = 0,
        string name = "HardwareEntropy",
        ulong? deterministicSeed = null,
        ulong maxBufferBytes = DefaultMaxBufferBytes,
        bool isHotPluggable = false)
    {
        ArgumentNullException.ThrowIfNull(buffers);
        ActorId = actorId;
        EdgeTileId = edgeTileId;
        Name = name;
        _buffers = buffers;
        MaxBufferBytes = maxBufferBytes;
        IsHotPluggable = isHotPluggable;

        if (deterministicSeed is ulong seed)
        {
            _useSeededPrng = true;
            var z = seed;
            _s0 = SplitMix64(ref z);
            _s1 = SplitMix64(ref z);
            _s2 = SplitMix64(ref z);
            _s3 = SplitMix64(ref z);
            Features = EntropyFeatures.DeterministicSeededTest;
        }
        else
        {
            Features = EntropyFeatures.HardwareCsprng;
        }
    }

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name { get; }

    public DeviceKind DeviceKind => DeviceKind.Entropy;

    public EntropyFeatures Features { get; }

    public uint DescriptorFlags => (uint)Features;

    public bool IsHotPluggable { get; }

    public uint Revision => 1;

    public ulong MaxBufferBytes { get; }

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Unclaimed;

    public ulong TotalBytesGenerated
    {
        get
        {
            lock (_rngLock)
            {
                return _totalBytesGenerated;
            }
        }
    }

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback)
    {
    }

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        EntropyCommandIds.GetEntropyInfo => CapPermissions.Send | CapPermissions.Read,
        EntropyCommandIds.GetRandomBytes => CapPermissions.Send | CapPermissions.Read,
        EntropyCommandIds.AllocBuffer => CapPermissions.Send | CapPermissions.Write,
        EntropyCommandIds.FreeBuffer => CapPermissions.Send | CapPermissions.Write,
        _ => null,
    };

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        return request.CommandOrTag switch
        {
            EntropyCommandIds.GetEntropyInfo => HandleGetInfo(),
            EntropyCommandIds.GetRandomBytes => HandleGetRandomBytes(request.Argument, request.Payload.Span),
            EntropyCommandIds.AllocBuffer => HandleAllocBuffer(request.Argument),
            EntropyCommandIds.FreeBuffer => HandleFreeBuffer(request.Payload.Span),
            _ => EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation),
        };
    }

    public void ApplyRecordedReply(EdgeIoRequest request, EdgeIoResponse recordedResponse)
    {
        if (request.CommandOrTag is EntropyCommandIds.AllocBuffer or EntropyCommandIds.FreeBuffer)
        {
            _ = HandleMessage(request);
            return;
        }

        if (request.CommandOrTag != EntropyCommandIds.GetRandomBytes
            || !recordedResponse.Succeeded
            || request.Payload.IsEmpty)
        {
            return;
        }

        if (!EntropyDmaRequest.TryDecode(request.Payload.Span, out var req))
        {
            return;
        }

        var recordedSpan = recordedResponse.PayloadBytes.Span;
        var count = (int)Math.Min(req.ByteCount, (uint)recordedSpan.Length);
        if (count <= 0 || !_buffers.TryTransferToDevice(req.Buffer, ActorId, CapPermissions.Write, out var backingArray, out _))
        {
            return;
        }

        try
        {
            var offset = (int)req.ByteOffset;
            if ((long)offset + count <= backingArray.Length)
            {
                recordedSpan[..count].CopyTo(backingArray.AsSpan(offset, count));
            }
        }
        finally
        {
            _buffers.TryReturnToCompute(req.Buffer, out _);
        }
    }

    public void ResetDevice(ushort abortErrorCode) => _buffers.ReclaimAllForDevice(ActorId);

    private EdgeIoResponse HandleGetInfo()
    {
        lock (_rngLock)
        {
            var info = new EntropyInfo(MaxRequestBytes, Features, _totalBytesGenerated);
            return EdgeIoResponse.OkScalar(MaxRequestBytes, info.Encode());
        }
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

        return _buffers.TryFree(cap, ActorId, out var err)
            ? EdgeIoResponse.OkScalar(0)
            : EdgeIoResponse.Fail(err);
    }

    private EdgeIoResponse HandleGetRandomBytes(ulong argument, ReadOnlySpan<byte> payload)
    {
        // Inline mode when payload is empty.
        if (payload.IsEmpty)
        {
            if (argument == 0 || argument > MaxRequestBytes)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            var output = new byte[(int)argument];
            FillRandomBytes(output);
            return EdgeIoResponse.OkScalar(argument, output);
        }

        // BufferCap DMA mode.
        if (!EntropyDmaRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (req.ByteCount == 0 || req.ByteCount > MaxRequestBytes)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if ((req.Buffer.Permissions & CapPermissions.Write) == 0)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        if ((ulong)req.ByteOffset + req.ByteCount > req.Buffer.ByteLength)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
        }

        if (!_buffers.TryTransferToDevice(req.Buffer, ActorId, CapPermissions.Write, out var backingArray, out var transferErr))
        {
            return EdgeIoResponse.Fail(transferErr);
        }

        try
        {
            var offset = (int)req.ByteOffset;
            var count = (int)req.ByteCount;
            if ((long)offset + count > backingArray.Length)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            var slice = backingArray.AsSpan(offset, count);
            FillRandomBytes(slice);
            return EdgeIoResponse.OkScalar(req.ByteCount, slice.ToArray());
        }
        finally
        {
            _buffers.TryReturnToCompute(req.Buffer, out _);
        }
    }

    private void FillRandomBytes(Span<byte> destination)
    {
        lock (_rngLock)
        {
            if (!_useSeededPrng)
            {
                RandomNumberGenerator.Fill(destination);
            }
            else
            {
                var i = 0;
                while (i + 8 <= destination.Length)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(i, 8), NextXoshiro64());
                    i += 8;
                }

                if (i < destination.Length)
                {
                    Span<byte> tail = stackalloc byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(tail, NextXoshiro64());
                    tail[..(destination.Length - i)].CopyTo(destination[i..]);
                }
            }

            _totalBytesGenerated += (ulong)destination.Length;
        }
    }

    private ulong NextXoshiro64()
    {
        var result = BitOperations.RotateLeft(_s1 * 5UL, 7) * 9UL;
        var t = _s1 << 17;

        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;
        _s2 ^= t;
        _s3 = BitOperations.RotateLeft(_s3, 45);
        return result;
    }

    private static ulong SplitMix64(ref ulong state)
    {
        state += 0x9E3779B97F4A7C15UL;
        var z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
