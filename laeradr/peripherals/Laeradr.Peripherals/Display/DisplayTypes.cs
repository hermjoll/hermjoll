using System.Buffers.Binary;
using Laeradr.Peripherals.Bus;

namespace Laeradr.Peripherals.Display;

[Flags]
public enum DisplayFeatures
{
    None = 0,
    DirtyRect = 1 << 0,
    Mailbox = 1 << 1,
    HdrRgba16F = 1 << 2,
    CommandList = 1 << 3,
    DynamicResize = 1 << 4,
    HotplugConnector = 1 << 5,
}

public enum PixelFormat
{
    None = 0,
    Rgba8888Srgb = 0x0001,
    Rgba16FLinear = 0x0002,
}

public enum PresentMode
{
    VSync = 0,
    Mailbox = 1,
}

public enum PresentStatus
{
    Displayed = 0,
    Superseded = 1,
}

public static class DisplayCommandIds
{
    public const ulong GetDisplayInfo = 0x0100;
    public const ulong ListModes = 0x0101;
    public const ulong SetMode = 0x0102;
    public const ulong AllocFramebuffer = 0x0103;
    public const ulong FreeFramebuffer = 0x0104;
    public const ulong PresentBuffer = 0x0105;
    public const ulong SubmitCommandList = 0x0106;
}

public static class DisplayStreamMask
{
    public const uint VSync = 1U << 0;
    public const uint ModeAndLink = 1U << 1;
    public const uint All = VSync | ModeAndLink;
}

public static class DisplayEventTag
{
    public const ushort VSync = 0x0001;
    public const ushort ModeChanged = 0x0002;
    public const ushort MonitorConnected = 0x0003;
    public const ushort MonitorDisconnected = 0x0004;
}

public readonly record struct DisplayMode(
    uint ModeId,
    uint Width,
    uint Height,
    uint StrideBytes,
    uint RefreshMhz,
    PixelFormat PixelFormat,
    ushort Flags)
{
    public const int ByteSize = 24;

    public static uint GetBytesPerPixel(PixelFormat format) => format switch
    {
        PixelFormat.Rgba8888Srgb => 4U,
        PixelFormat.Rgba16FLinear => 8U,
        _ => 0U,
    };

    public static bool TryComputeAlignedStride(uint width, PixelFormat format, out uint strideBytes)
    {
        var bpp = GetBytesPerPixel(format);
        if (bpp == 0 || width == 0)
        {
            strideBytes = 0;
            return false;
        }

        var raw = (ulong)width * bpp;
        var aligned = BufferCapTable.AlignUp64(raw);
        if (aligned == 0 || aligned > uint.MaxValue)
        {
            strideBytes = 0;
            return false;
        }

        strideBytes = (uint)aligned;
        return true;
    }

    public static uint ComputeAlignedStride(uint width, PixelFormat format) =>
        TryComputeAlignedStride(width, format, out var stride) ? stride : 0U;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"DisplayMode requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], ModeId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], Width);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], Height);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], StrideBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..20], RefreshMhz);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[20..22], (ushort)PixelFormat);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[22..24], Flags);
    }

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        WriteTo(bytes);
        return bytes;
    }

    public static DisplayMode ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"DisplayMode requires at least {ByteSize} bytes.", nameof(source));
        }

        return new DisplayMode(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[16..20]),
            (PixelFormat)BinaryPrimitives.ReadUInt16LittleEndian(source[20..22]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[22..24]));
    }
}

public readonly record struct DisplayInfo(
    DisplayMode ActiveMode,
    DisplayFeatures Features,
    uint CmdSchemaVersion,
    ushort MaxInFlightPresents,
    bool Connected,
    uint DpiScaleMilli)
{
    public const int ByteSize = 40;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        ActiveMode.WriteTo(bytes.AsSpan(0, DisplayMode.ByteSize));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), (uint)Features);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), CmdSchemaVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32, 2), MaxInFlightPresents);
        bytes[34] = Connected ? (byte)1 : (byte)0;
        bytes[35] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36, 4), DpiScaleMilli);
        return bytes;
    }

    public static DisplayInfo Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"DisplayInfo requires at least {ByteSize} bytes.", nameof(source));
        }

        return new DisplayInfo(
            DisplayMode.ReadFrom(source[..DisplayMode.ByteSize]),
            (DisplayFeatures)BinaryPrimitives.ReadUInt32LittleEndian(source[24..28]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[28..32]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[32..34]),
            source[34] != 0,
            BinaryPrimitives.ReadUInt32LittleEndian(source[36..40]));
    }
}

public readonly record struct SetModeRequest(
    uint Width,
    uint Height,
    uint RefreshMhz,
    PixelFormat PixelFormat)
{
    public const int ByteSize = 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), Width);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), Height);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), RefreshMhz);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12, 2), (ushort)PixelFormat);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14, 2), 0);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out SetModeRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        request = new SetModeRequest(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            (PixelFormat)BinaryPrimitives.ReadUInt16LittleEndian(source[12..14]));
        return true;
    }
}

public readonly record struct AllocFramebufferRequest(
    uint Width,
    uint Height,
    PixelFormat PixelFormat)
{
    public const int ByteSize = 12;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), Width);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), Height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), (ushort)PixelFormat);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10, 2), 0);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out AllocFramebufferRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        request = new AllocFramebufferRequest(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            (PixelFormat)BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]));
        return true;
    }
}

public readonly record struct DirtyRect(uint X, uint Y, uint Width, uint Height);

public readonly record struct PresentBufferRequest(
    BufferCap Buffer,
    uint Width,
    uint Height,
    uint StrideBytes,
    PixelFormat PixelFormat,
    PresentMode PresentMode,
    bool HasDirtyRect,
    DirtyRect DirtyRect)
{
    public const int ByteSize = BufferCap.ByteSize + 32;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Buffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        var meta = bytes.AsSpan(BufferCap.ByteSize);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[0..4], Width);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[4..8], Height);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[8..12], StrideBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(meta[12..14], (ushort)PixelFormat);
        meta[14] = (byte)PresentMode;
        meta[15] = HasDirtyRect ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(meta[16..20], DirtyRect.X);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[20..24], DirtyRect.Y);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[24..28], DirtyRect.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(meta[28..32], DirtyRect.Height);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out PresentBufferRequest request)
    {
        if (source.Length < ByteSize || !BufferCap.TryReadFrom(source, out var cap))
        {
            request = default;
            return false;
        }

        var meta = source[BufferCap.ByteSize..];
        request = new PresentBufferRequest(
            cap,
            BinaryPrimitives.ReadUInt32LittleEndian(meta[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(meta[4..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(meta[8..12]),
            (PixelFormat)BinaryPrimitives.ReadUInt16LittleEndian(meta[12..14]),
            (PresentMode)meta[14],
            meta[15] != 0,
            new DirtyRect(
                BinaryPrimitives.ReadUInt32LittleEndian(meta[16..20]),
                BinaryPrimitives.ReadUInt32LittleEndian(meta[20..24]),
                BinaryPrimitives.ReadUInt32LittleEndian(meta[24..28]),
                BinaryPrimitives.ReadUInt32LittleEndian(meta[28..32])));
        return true;
    }
}

public readonly record struct PresentResult(
    BufferCap Buffer,
    ulong PresentedFrameSeq,
    ulong PresentClockTicks,
    PresentStatus Status)
{
    public const int ByteSize = BufferCap.ByteSize + 20;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Buffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        var tail = bytes.AsSpan(BufferCap.ByteSize);
        BinaryPrimitives.WriteUInt64LittleEndian(tail[0..8], PresentedFrameSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(tail[8..16], PresentClockTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(tail[16..18], (ushort)Status);
        BinaryPrimitives.WriteUInt16LittleEndian(tail[18..20], 0);
        return bytes;
    }

    public static PresentResult Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize || !BufferCap.TryReadFrom(source, out var cap))
        {
            throw new ArgumentException($"PresentResult requires at least {ByteSize} bytes.", nameof(source));
        }

        var tail = source[BufferCap.ByteSize..];
        return new PresentResult(
            cap,
            BinaryPrimitives.ReadUInt64LittleEndian(tail[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(tail[8..16]),
            (PresentStatus)BinaryPrimitives.ReadUInt16LittleEndian(tail[16..18]));
    }
}

public readonly record struct VSyncEvent(
    ulong FrameSeq,
    ulong ClockTicks,
    uint CoalescedVBlanks)
{
    public const int ByteSize = 24;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), FrameSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), ClockTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), CoalescedVBlanks);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), 0);
        return bytes;
    }

    public static VSyncEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"VSyncEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new VSyncEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[16..20]));
    }
}

public readonly record struct DisplayModeEvent(DisplayMode Mode, uint DpiScaleMilli)
{
    public const int ByteSize = DisplayMode.ByteSize + 4;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Mode.WriteTo(bytes.AsSpan(0, DisplayMode.ByteSize));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(DisplayMode.ByteSize, 4), DpiScaleMilli);
        return bytes;
    }

    public static DisplayModeEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"DisplayModeEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new DisplayModeEvent(
            DisplayMode.ReadFrom(source[..DisplayMode.ByteSize]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[DisplayMode.ByteSize..(DisplayMode.ByteSize + 4)]));
    }
}

public sealed class DisplayFrameEventArgs(
    ulong frameSeq,
    uint width,
    uint height,
    uint strideBytes,
    PixelFormat pixelFormat,
    bool hasDirtyRect,
    DirtyRect dirtyRect) : EventArgs
{
    public ulong FrameSeq { get; } = frameSeq;

    public uint Width { get; } = width;

    public uint Height { get; } = height;

    public uint StrideBytes { get; } = strideBytes;

    public PixelFormat PixelFormat { get; } = pixelFormat;

    public bool HasDirtyRect { get; } = hasDirtyRect;

    public DirtyRect DirtyRect { get; } = dirtyRect;
}
