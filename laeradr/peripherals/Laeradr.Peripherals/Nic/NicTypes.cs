using System.Buffers.Binary;
using Laeradr.Peripherals.Bus;

namespace Laeradr.Peripherals.Nic;

[Flags]
public enum NicFeatures
{
    None = 0,
    SupportsJumbo = 1 << 0,
    SupportsInlineFastPath = 1 << 1,
    SupportsPromiscuous = 1 << 2,
    SupportsMulticastFilter = 1 << 3,
    HardwareCrc = 1 << 4,
    VirtualBackend = 1 << 5,
}

[Flags]
public enum NicFrameAttributes
{
    None = 0,
    Broadcast = 1 << 0,
    Multicast = 1 << 1,
    Truncated = 1 << 2,
    Inline = 1 << 3,
}

public enum TxStatus
{
    Sent = 0,
    LinkDown = 1,
    Dropped = 2,
}

public static class NicProtocolTags
{
    public const ushort Flip = 0x88F0;
    public const ushort LinkDiscovery = 0x88F1;
    public const ushort IPv4 = 0x0800;
    public const ushort IPv6 = 0x86DD;
}

public static class NicConstants
{
    public const ulong BroadcastAddress = 0xFFFF_FFFF_FFFF_FFFFUL;
    public const ulong MulticastBitMask = 1UL << 40;
    public const ushort DefaultMtu = 1500;
    public const ushort MinMtu = 256;
    public const ushort MaxJumboMtu = 9000;
    public const int MaxInlinePayloadBytes = 64;
}

public static class NicCommandIds
{
    public const ulong GetNicInfo = 0x0300;
    public const ulong GetNicStats = 0x0301;
    public const ulong ConfigureNic = 0x0302;
    public const ulong AllocPacketBuffer = 0x0303;
    public const ulong FreePacketBuffer = 0x0304;
    public const ulong TransmitBuffer = 0x0305;
    public const ulong TransmitInline = 0x0306;
    public const ulong PostRxBuffer = 0x0307;
    public const ulong DrainRxBuffers = 0x0308;
}

public static class NicStreamMask
{
    public const uint RxFrames = 1U << 0;
    public const uint LinkState = 1U << 1;
    public const uint All = RxFrames | LinkState;
}

public static class NicEventTag
{
    public const ushort RxBufferFrame = 0x0001;
    public const ushort RxInlineFrame = 0x0002;
    public const ushort LinkStateChanged = 0x0003;
}

/// <summary>
/// Fixed 24-byte little-endian protocol-agnostic L2 frame header (SPEC-HARDWARE-NIC Section 2).
/// </summary>
public readonly record struct NicFrameHeader(
    ulong DstAddr,
    ulong SrcAddr,
    ushort ProtocolTag,
    ushort PayloadLength,
    NicFrameAttributes Flags,
    ushort Reserved = 0)
{
    public const int ByteSize = 24;

    public bool IsBroadcast => DstAddr == NicConstants.BroadcastAddress;

    public bool IsMulticast => !IsBroadcast && (DstAddr & NicConstants.MulticastBitMask) != 0;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"NicFrameHeader requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[0..8], DstAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], SrcAddr);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[16..18], ProtocolTag);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[18..20], PayloadLength);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[20..22], (ushort)Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[22..24], Reserved);
    }

    public static NicFrameHeader ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"NicFrameHeader requires at least {ByteSize} bytes.", nameof(source));
        }

        return new NicFrameHeader(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[18..20]),
            (NicFrameAttributes)BinaryPrimitives.ReadUInt16LittleEndian(source[20..22]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[22..24]));
    }
}

public readonly record struct NicInfo(
    ulong HwAddr,
    NicFeatures Features,
    ushort ActiveMtu,
    ushort MaxMtu,
    ushort MaxTxInFlight,
    ushort MaxRxPool,
    bool LinkUp,
    bool Promiscuous,
    uint LinkSpeedMbps)
{
    public const int ByteSize = 26;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), HwAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), (uint)Features);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12, 2), ActiveMtu);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14, 2), MaxMtu);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16, 2), MaxTxInFlight);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18, 2), MaxRxPool);
        bytes[20] = LinkUp ? (byte)1 : (byte)0;
        bytes[21] = Promiscuous ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(22, 4), LinkSpeedMbps);
        return bytes;
    }

    public static NicInfo Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"NicInfo requires at least {ByteSize} bytes.", nameof(source));
        }

        return new NicInfo(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            (NicFeatures)BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[12..14]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[14..16]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[18..20]),
            source[20] != 0,
            source[21] != 0,
            BinaryPrimitives.ReadUInt32LittleEndian(source[22..26]));
    }
}

public readonly record struct NicStats(
    ulong TxFrames,
    ulong TxBytes,
    ulong RxFrames,
    ulong RxBytes,
    ulong TxDropped,
    ulong RxDroppedNoCredit,
    ulong RxDroppedNoBuffer,
    ulong RxCrcErrors)
{
    public const int ByteSize = 64;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), TxFrames);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), TxBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16, 8), RxFrames);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24, 8), RxBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32, 8), TxDropped);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40, 8), RxDroppedNoCredit);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(48, 8), RxDroppedNoBuffer);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(56, 8), RxCrcErrors);
        return bytes;
    }

    public static NicStats Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"NicStats requires at least {ByteSize} bytes.", nameof(source));
        }

        return new NicStats(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[16..24]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[24..32]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[32..40]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[40..48]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[48..56]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[56..64]));
    }
}

public readonly record struct NicConfig(
    ushort Mtu,
    byte Promiscuous,
    byte InlineRxThreshold)
{
    public const int ByteSize = 4;
    public const byte KeepPromiscuous = 255;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0, 2), Mtu);
        bytes[2] = Promiscuous;
        bytes[3] = InlineRxThreshold;
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out NicConfig config)
    {
        if (source.Length < ByteSize)
        {
            config = default;
            return false;
        }

        config = new NicConfig(
            BinaryPrimitives.ReadUInt16LittleEndian(source[0..2]),
            source[2],
            source[3]);
        return true;
    }
}

public readonly record struct TxMeta(
    ulong DstAddr,
    ushort ProtocolTag,
    ushort PayloadOffset,
    ushort PayloadLength,
    NicFrameAttributes Flags = NicFrameAttributes.None)
{
    public const int ByteSize = 16;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"TxMeta requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[0..8], DstAddr);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[8..10], ProtocolTag);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[10..12], PayloadOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[12..14], PayloadLength);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[14..16], (ushort)Flags);
    }

    public static bool TryReadFrom(ReadOnlySpan<byte> source, out TxMeta meta)
    {
        if (source.Length < ByteSize)
        {
            meta = default;
            return false;
        }

        meta = new TxMeta(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[10..12]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[12..14]),
            (NicFrameAttributes)BinaryPrimitives.ReadUInt16LittleEndian(source[14..16]));
        return true;
    }
}

public readonly record struct TransmitBufferRequest(BufferCap Buffer, TxMeta Meta)
{
    public const int ByteSize = BufferCap.ByteSize + TxMeta.ByteSize;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Buffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        Meta.WriteTo(bytes.AsSpan(BufferCap.ByteSize, TxMeta.ByteSize));
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out TransmitBufferRequest request)
    {
        if (source.Length < ByteSize
            || !BufferCap.TryReadFrom(source, out var buffer)
            || !TxMeta.TryReadFrom(source[BufferCap.ByteSize..], out var meta))
        {
            request = default;
            return false;
        }

        request = new TransmitBufferRequest(buffer, meta);
        return true;
    }
}

public readonly record struct TxResult(
    BufferCap Buffer,
    ulong TxSeq,
    ulong ClockTicks,
    TxStatus Status)
{
    public const int ByteSize = BufferCap.ByteSize + 20;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Buffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        var tail = bytes.AsSpan(BufferCap.ByteSize);
        BinaryPrimitives.WriteUInt64LittleEndian(tail[0..8], TxSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(tail[8..16], ClockTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(tail[16..18], (ushort)Status);
        BinaryPrimitives.WriteUInt16LittleEndian(tail[18..20], 0);
        return bytes;
    }

    public static TxResult Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize || !BufferCap.TryReadFrom(source, out var buffer))
        {
            throw new ArgumentException($"TxResult requires at least {ByteSize} bytes.", nameof(source));
        }

        var tail = source[BufferCap.ByteSize..];
        return new TxResult(
            buffer,
            BinaryPrimitives.ReadUInt64LittleEndian(tail[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(tail[8..16]),
            (TxStatus)BinaryPrimitives.ReadUInt16LittleEndian(tail[16..18]));
    }
}

public readonly record struct TxInlineResult(
    ulong TxSeq,
    ulong ClockTicks,
    TxStatus Status)
{
    public const int ByteSize = 20;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), TxSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), ClockTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16, 2), (ushort)Status);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18, 2), 0);
        return bytes;
    }

    public static TxInlineResult Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"TxInlineResult requires at least {ByteSize} bytes.", nameof(source));
        }

        return new TxInlineResult(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            (TxStatus)BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]));
    }
}

public readonly record struct RxBufferFrameEvent(
    BufferCap Buffer,
    ulong RxSeq,
    ulong ClockTicks,
    NicFrameHeader Header,
    uint DroppedSinceLast)
{
    public const int ByteSize = BufferCap.ByteSize + 16 + NicFrameHeader.ByteSize + 4;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Buffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        var p = BufferCap.ByteSize;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(p, 8), RxSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(p + 8, 8), ClockTicks);
        Header.WriteTo(bytes.AsSpan(p + 16, NicFrameHeader.ByteSize));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(p + 16 + NicFrameHeader.ByteSize, 4), DroppedSinceLast);
        return bytes;
    }

    public static RxBufferFrameEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize || !BufferCap.TryReadFrom(source, out var buffer))
        {
            throw new ArgumentException($"RxBufferFrameEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        var p = BufferCap.ByteSize;
        return new RxBufferFrameEvent(
            buffer,
            BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(p, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(p + 8, 8)),
            NicFrameHeader.ReadFrom(source.Slice(p + 16, NicFrameHeader.ByteSize)),
            BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(p + 16 + NicFrameHeader.ByteSize, 4)));
    }
}

public readonly record struct RxInlineFrameEvent(
    ulong RxSeq,
    ulong ClockTicks,
    NicFrameHeader Header,
    uint DroppedSinceLast,
    ReadOnlyMemory<byte> Payload)
{
    public const int FixedHeaderSize = 16 + NicFrameHeader.ByteSize + 4;

    public byte[] Encode()
    {
        var bytes = new byte[FixedHeaderSize + Payload.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), RxSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), ClockTicks);
        Header.WriteTo(bytes.AsSpan(16, NicFrameHeader.ByteSize));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16 + NicFrameHeader.ByteSize, 4), DroppedSinceLast);
        Payload.Span.CopyTo(bytes.AsSpan(FixedHeaderSize));
        return bytes;
    }

    public static RxInlineFrameEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < FixedHeaderSize)
        {
            throw new ArgumentException($"RxInlineFrameEvent requires at least {FixedHeaderSize} bytes.", nameof(source));
        }

        var header = NicFrameHeader.ReadFrom(source.Slice(16, NicFrameHeader.ByteSize));
        var payloadLen = header.PayloadLength;
        if (source.Length < FixedHeaderSize + payloadLen)
        {
            throw new ArgumentException("RxInlineFrameEvent payload truncated.", nameof(source));
        }

        var payload = payloadLen == 0 ? ReadOnlyMemory<byte>.Empty : source.Slice(FixedHeaderSize, payloadLen).ToArray();
        return new RxInlineFrameEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            header,
            BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(16 + NicFrameHeader.ByteSize, 4)),
            payload);
    }
}

public readonly record struct LinkStateChangedEvent(
    ulong ClockTicks,
    bool LinkUp,
    uint LinkSpeedMbps,
    ushort ActiveMtu)
{
    public const int ByteSize = 20;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), ClockTicks);
        bytes[8] = LinkUp ? (byte)1 : (byte)0;
        // Bytes 9..12 reserved.
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), LinkSpeedMbps);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16, 2), ActiveMtu);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18, 2), 0);
        return bytes;
    }

    public static LinkStateChangedEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"LinkStateChangedEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new LinkStateChangedEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            source[8] != 0,
            BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]));
    }
}
