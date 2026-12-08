using System.Buffers.Binary;

namespace Laeradr.Peripherals.Input;

[Flags]
public enum InputEventAttributes
{
    None = 0,
    Coalesced = 1 << 0,
    DroppedPreceding = 1 << 1,
}

[Flags]
public enum KeyboardFeatures
{
    None = 0,
    ProvidesUtf8 = 1 << 8,
    HasLeds = 1 << 9,
}

[Flags]
public enum PointerFeatures
{
    None = 0,
    SupportsAbsolute = 1 << 8,
    SupportsRelative = 1 << 9,
    HasHScroll = 1 << 10,
}

[Flags]
public enum ImuFeatures
{
    None = 0,
    HasLinearAccel = 1 << 8,
    HasAngularVel = 1 << 9,
    HasMagnetometer = 1 << 10,
    SupportsStream = 1 << 11,
    SupportsRangeConfig = 1 << 12,
}

[Flags]
public enum ImuValidAxesMask
{
    None = 0,
    LinearAccel = 1 << 0,
    AngularVel = 1 << 1,
}

public enum KeyAction
{
    Up = 0,
    Down = 1,
    Repeat = 2,
}

[Flags]
public enum KeyModifiers
{
    None = 0,
    LShift = 1 << 0,
    RShift = 1 << 1,
    LCtrl = 1 << 2,
    RCtrl = 1 << 3,
    LAlt = 1 << 4,
    RAlt = 1 << 5,
    LMeta = 1 << 6,
    RMeta = 1 << 7,
    CapsLock = 1 << 8,
    NumLock = 1 << 9,
}

public enum PointerMode
{
    Absolute = 0,
    Relative = 1,
}

public static class InputCommandIds
{
    public const ulong GetKeyboardInfo = 0x0200;
    public const ulong SetLeds = 0x0201;

    public const ulong GetPointerInfo = 0x0210;
    public const ulong SetPointerMode = 0x0211;

    public const ulong GetImuInfo = 0x0220;
    public const ulong ConfigureImu = 0x0221;
    public const ulong SampleNow = 0x0222;
}

public static class InputEventKinds
{
    public const ushort KeyEvent = 0x0101;
    public const ushort PointerMotionAbs = 0x0201;
    public const ushort PointerMotionRel = 0x0202;
    public const ushort PointerButton = 0x0203;
    public const ushort PointerScroll = 0x0204;
    public const ushort ImuSample = 0x0301;
}

public static class KeyboardStreamMask
{
    public const uint KeyEvents = 1U << 0;
}

public static class PointerStreamMask
{
    public const uint Motion = 1U << 0;
    public const uint Buttons = 1U << 1;
    public const uint Scroll = 1U << 2;
    public const uint All = Motion | Buttons | Scroll;
}

public static class ImuStreamMask
{
    public const uint Samples = 1U << 0;
}

/// <summary>
/// Common fixed 24-byte little-endian header prefixed to all pushed Input &amp; Sensor events.
/// </summary>
public readonly record struct InputEventHeader(
    ulong EventSeq,
    ulong ClockTicks,
    ushort EventKind,
    InputEventAttributes Flags,
    uint DroppedCount)
{
    public const int ByteSize = 24;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"InputEventHeader requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[0..8], EventSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], ClockTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[16..18], EventKind);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[18..20], (ushort)Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..24], DroppedCount);
    }

    public static InputEventHeader ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"InputEventHeader requires at least {ByteSize} bytes.", nameof(source));
        }

        return new InputEventHeader(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]),
            (InputEventAttributes)BinaryPrimitives.ReadUInt16LittleEndian(source[18..20]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[20..24]));
    }
}

public readonly record struct KeyboardInfo(
    uint FeatureFlags,
    ushort KeyQueueCapacity,
    byte LedState)
{
    public const int ByteSize = 8;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), FeatureFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), KeyQueueCapacity);
        bytes[6] = LedState;
        bytes[7] = 0;
        return bytes;
    }

    public static KeyboardInfo Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"KeyboardInfo requires at least {ByteSize} bytes.", nameof(source));
        }

        return new KeyboardInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]),
            source[6]);
    }
}

public readonly record struct KeyEvent(
    InputEventHeader Header,
    ushort HidUsage,
    KeyAction Action,
    KeyModifiers Modifiers,
    uint Utf8Codepoint)
{
    public const int ByteSize = InputEventHeader.ByteSize + 12;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Header.WriteTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(24, 2), HidUsage);
        bytes[26] = (byte)Action;
        bytes[27] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28, 2), (ushort)Modifiers);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(30, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), Utf8Codepoint);
        return bytes;
    }

    public static KeyEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"KeyEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new KeyEvent(
            InputEventHeader.ReadFrom(source),
            BinaryPrimitives.ReadUInt16LittleEndian(source[24..26]),
            (KeyAction)source[26],
            (KeyModifiers)BinaryPrimitives.ReadUInt16LittleEndian(source[28..30]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[32..36]));
    }
}

public readonly record struct PointerInfo(
    uint FeatureFlags,
    PointerMode ActiveMode,
    byte ButtonCount,
    ushort QueueCapacity,
    uint AbsMaxX,
    uint AbsMaxY)
{
    public const int ByteSize = 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), FeatureFlags);
        bytes[4] = (byte)ActiveMode;
        bytes[5] = ButtonCount;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), QueueCapacity);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), AbsMaxX);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), AbsMaxY);
        return bytes;
    }

    public static PointerInfo Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"PointerInfo requires at least {ByteSize} bytes.", nameof(source));
        }

        return new PointerInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            (PointerMode)source[4],
            source[5],
            BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]));
    }
}

public readonly record struct PointerMotionAbsEvent(
    InputEventHeader Header,
    uint X,
    uint Y,
    uint ButtonsMask,
    uint CoalescedCount)
{
    public const int ByteSize = InputEventHeader.ByteSize + 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Header.WriteTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), X);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), Y);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), ButtonsMask);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36, 4), CoalescedCount);
        return bytes;
    }

    public static PointerMotionAbsEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"PointerMotionAbsEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new PointerMotionAbsEvent(
            InputEventHeader.ReadFrom(source),
            BinaryPrimitives.ReadUInt32LittleEndian(source[24..28]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[28..32]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[32..36]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[36..40]));
    }
}

public readonly record struct PointerMotionRelEvent(
    InputEventHeader Header,
    int Dx,
    int Dy,
    uint ButtonsMask,
    uint CoalescedCount)
{
    public const int ByteSize = InputEventHeader.ByteSize + 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Header.WriteTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24, 4), Dx);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28, 4), Dy);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), ButtonsMask);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36, 4), CoalescedCount);
        return bytes;
    }

    public static PointerMotionRelEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"PointerMotionRelEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new PointerMotionRelEvent(
            InputEventHeader.ReadFrom(source),
            BinaryPrimitives.ReadInt32LittleEndian(source[24..28]),
            BinaryPrimitives.ReadInt32LittleEndian(source[28..32]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[32..36]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[36..40]));
    }
}

public readonly record struct PointerButtonEvent(
    InputEventHeader Header,
    ushort ButtonId,
    bool IsDown,
    uint ButtonsMask,
    int XOrDx,
    int YOrDy)
{
    public const int ByteSize = InputEventHeader.ByteSize + 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Header.WriteTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(24, 2), ButtonId);
        bytes[26] = IsDown ? (byte)1 : (byte)0;
        bytes[27] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), ButtonsMask);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32, 4), XOrDx);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(36, 4), YOrDy);
        return bytes;
    }

    public static PointerButtonEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"PointerButtonEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new PointerButtonEvent(
            InputEventHeader.ReadFrom(source),
            BinaryPrimitives.ReadUInt16LittleEndian(source[24..26]),
            source[26] != 0,
            BinaryPrimitives.ReadUInt32LittleEndian(source[28..32]),
            BinaryPrimitives.ReadInt32LittleEndian(source[32..36]),
            BinaryPrimitives.ReadInt32LittleEndian(source[36..40]));
    }
}

public readonly record struct PointerScrollEvent(
    InputEventHeader Header,
    int WheelXMilli,
    int WheelYMilli,
    uint CoalescedCount)
{
    public const int ByteSize = InputEventHeader.ByteSize + 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Header.WriteTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24, 4), WheelXMilli);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28, 4), WheelYMilli);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), CoalescedCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36, 4), 0);
        return bytes;
    }

    public static PointerScrollEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"PointerScrollEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new PointerScrollEvent(
            InputEventHeader.ReadFrom(source),
            BinaryPrimitives.ReadInt32LittleEndian(source[24..28]),
            BinaryPrimitives.ReadInt32LittleEndian(source[28..32]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[32..36]));
    }
}

public readonly record struct ImuInfo(
    uint FeatureFlags,
    ushort CurrentRateHz,
    ushort MaxRateHz,
    ushort AccelRangeG,
    ushort GyroRangeDps)
{
    public const int ByteSize = 14;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), FeatureFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), CurrentRateHz);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), MaxRateHz);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), AccelRangeG);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10, 2), GyroRangeDps);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12, 2), 0);
        return bytes;
    }

    public static ImuInfo Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"ImuInfo requires at least {ByteSize} bytes.", nameof(source));
        }

        return new ImuInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[10..12]));
    }
}

public readonly record struct ImuConfig(
    ushort SampleRateHz,
    ushort AccelRangeG,
    ushort GyroRangeDps)
{
    public const int ByteSize = 8;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0, 2), SampleRateHz);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2, 2), AccelRangeG);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), GyroRangeDps);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), 0);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out ImuConfig config)
    {
        if (source.Length < ByteSize)
        {
            config = default;
            return false;
        }

        config = new ImuConfig(
            BinaryPrimitives.ReadUInt16LittleEndian(source[0..2]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[2..4]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]));
        return true;
    }
}

public readonly record struct ImuSample(
    ulong ClockTicks,
    float Ax,
    float Ay,
    float Az,
    float Gx,
    float Gy,
    float Gz,
    ImuValidAxesMask ValidAxesMask)
{
    public const int ByteSize = 36;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), ClockTicks);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(8, 4), Ax);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(12, 4), Ay);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(16, 4), Az);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(20, 4), Gx);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(24, 4), Gy);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(28, 4), Gz);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), (uint)ValidAxesMask);
        return bytes;
    }

    public static ImuSample Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"ImuSample requires at least {ByteSize} bytes.", nameof(source));
        }

        return new ImuSample(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadSingleLittleEndian(source[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(source[12..16]),
            BinaryPrimitives.ReadSingleLittleEndian(source[16..20]),
            BinaryPrimitives.ReadSingleLittleEndian(source[20..24]),
            BinaryPrimitives.ReadSingleLittleEndian(source[24..28]),
            BinaryPrimitives.ReadSingleLittleEndian(source[28..32]),
            (ImuValidAxesMask)BinaryPrimitives.ReadUInt32LittleEndian(source[32..36]));
    }
}

public readonly record struct ImuSampleEvent(
    InputEventHeader Header,
    float Ax,
    float Ay,
    float Az,
    float Gx,
    float Gy,
    float Gz,
    ImuValidAxesMask ValidAxesMask,
    uint CoalescedSamples)
{
    public const int ByteSize = InputEventHeader.ByteSize + 32;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Header.WriteTo(bytes);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(24, 4), Ax);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(28, 4), Ay);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(32, 4), Az);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(36, 4), Gx);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(40, 4), Gy);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(44, 4), Gz);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(48, 4), (uint)ValidAxesMask);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(52, 4), CoalescedSamples);
        return bytes;
    }

    public static ImuSampleEvent Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"ImuSampleEvent requires at least {ByteSize} bytes.", nameof(source));
        }

        return new ImuSampleEvent(
            InputEventHeader.ReadFrom(source),
            BinaryPrimitives.ReadSingleLittleEndian(source[24..28]),
            BinaryPrimitives.ReadSingleLittleEndian(source[28..32]),
            BinaryPrimitives.ReadSingleLittleEndian(source[32..36]),
            BinaryPrimitives.ReadSingleLittleEndian(source[36..40]),
            BinaryPrimitives.ReadSingleLittleEndian(source[40..44]),
            BinaryPrimitives.ReadSingleLittleEndian(source[44..48]),
            (ImuValidAxesMask)BinaryPrimitives.ReadUInt32LittleEndian(source[48..52]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[52..56]));
    }
}
