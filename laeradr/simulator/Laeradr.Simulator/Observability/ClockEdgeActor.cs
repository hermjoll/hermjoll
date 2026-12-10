using System.Buffers.Binary;
using Laeradr.Isa.Model;

namespace Laeradr.Simulator.Observability;

public enum ClockCommand
{
    Now = 0,
    After = 1,
    GetUtcJulianDate = 2,
    SetUtcCalibration = 3,
}

[Flags]
public enum ClockStatus
{
    None = 0,
    RtcValid = 1 << 0,
    NetworkSynced = 1 << 1,
    HostBacked = 1 << 2,
}

/// <summary>
/// 32-byte little-endian hardware RTC payload returned by <see cref="ClockCommand.GetUtcJulianDate"/>.
/// </summary>
public readonly record struct JulianDateClockReading(
    JulianDate UtcJulianDate,
    ulong MonotonicTicks,
    uint UncertaintyNs,
    ClockStatus Status)
{
    public const int ByteSize = 32;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(0, 8), UtcJulianDate.JulianDayNumber);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), UtcJulianDate.DayFractionNs);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16, 8), MonotonicTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), UncertaintyNs);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), (uint)Status);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> payload, out JulianDateClockReading reading)
    {
        if (payload.Length != ByteSize)
        {
            reading = default;
            return false;
        }

        var jdn = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(0, 8));
        var fracNs = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(8, 8));
        if (fracNs >= JulianDate.NanosecondsPerDay)
        {
            reading = default;
            return false;
        }

        var mono = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(16, 8));
        var unc = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(24, 4));
        var status = (ClockStatus)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(28, 4));
        reading = new JulianDateClockReading(new JulianDate(jdn, fracNs), mono, unc, status);
        return true;
    }
}

/// <summary>
/// 16-byte little-endian RTC calibration request for <see cref="ClockCommand.SetUtcCalibration"/>.
/// </summary>
public readonly record struct UtcCalibrationRequest(
    long OffsetNs,
    int SlewPpm,
    ClockStatus Status)
{
    public const int ByteSize = 16;
    public const int MaxAbsSlewPpm = 500;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(0, 8), OffsetNs);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8, 4), SlewPpm);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), (uint)Status);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> payload, out UtcCalibrationRequest request)
    {
        if (payload.Length != ByteSize)
        {
            request = default;
            return false;
        }

        var offsetNs = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(0, 8));
        var slewPpm = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
        var status = (ClockStatus)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4));
        if (Math.Abs((long)slewPpm) > MaxAbsSlewPpm)
        {
            request = default;
            return false;
        }

        request = new UtcCalibrationRequest(offsetNs, slewPpm, status);
        return true;
    }
}

/// <summary>
/// Built-in board-level monotonic oscillator &amp; Julian Date UTC RTC edge-tile actor (SPEC-LAERADR-OBSERVABILITY-IO).
/// Isolates real/monotonic time at one edge tile so asynchronous tiles never require a synchronized clock tree.
/// </summary>
public sealed class ClockEdgeActor : IEdgeTileActor
{
    private readonly ulong _initialTicks;
    private readonly ulong _tickIncrement;
    private ulong _monotonicTicks;
    private Func<JulianDate>? _utcSource;
    private long _calibrationOffsetNs;
    private int _slewPpm;
    private uint _uncertaintyNs;
    private ClockStatus _status;

    public ClockEdgeActor(
        uint actorId = 1,
        ushort edgeTileId = 0,
        ulong initialTicks = 1_000,
        ulong tickIncrement = 10,
        Func<JulianDate>? utcSource = null,
        ClockStatus initialStatus = ClockStatus.RtcValid)
    {
        ActorId = actorId;
        EdgeTileId = edgeTileId;
        _initialTicks = initialTicks;
        _monotonicTicks = initialTicks;
        _tickIncrement = tickIncrement;
        _utcSource = utcSource;
        _status = utcSource is not null ? (initialStatus | ClockStatus.RtcValid) : initialStatus;
        _uncertaintyNs = utcSource is not null ? 1_000_000u : uint.MaxValue;
    }

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name => "Clock";

    public ulong CurrentTicks => _monotonicTicks;

    public long CalibrationOffsetNs => _calibrationOffsetNs;

    public int SlewPpm => _slewPpm;

    public ClockStatus Status => _status;

    public void Advance(ulong deltaTicks) => _monotonicTicks += deltaTicks;

    /// <summary>
    /// Attaches or replaces the host/simulator UTC Julian Date source (e.g., live host UTC or injected test clock).
    /// </summary>
    public void SetUtcSource(Func<JulianDate>? utcSource, ClockStatus status = ClockStatus.RtcValid | ClockStatus.HostBacked, uint uncertaintyNs = 1_000_000u)
    {
        _utcSource = utcSource;
        _status = status;
        _uncertaintyNs = uncertaintyNs;
    }

    /// <summary>
    /// Reads the current calibrated UTC <see cref="JulianDate"/> co-latched with monotonic ticks.
    /// </summary>
    public JulianDateClockReading ReadUtcJulianDate()
    {
        var baseJd = _utcSource is not null
            ? _utcSource()
            : JulianDate.J2000.AddNanoseconds((long)Math.Min(_monotonicTicks - _initialTicks, (ulong)long.MaxValue / 1_000_000UL) * 1_000_000L);

        var calibrated = _calibrationOffsetNs != 0
            ? baseJd.AddNanoseconds(_calibrationOffsetNs)
            : baseJd;

        return new JulianDateClockReading(calibrated, _monotonicTicks, _uncertaintyNs, _status);
    }

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        var command = (ClockCommand)request.CommandOrTag;
        switch (command)
        {
            case ClockCommand.Now:
                {
                    var now = _monotonicTicks;
                    _monotonicTicks += _tickIncrement;
                    var bytes = new byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes, now);
                    return EdgeIoResponse.OkScalar(now, bytes);
                }

            case ClockCommand.After:
                {
                    var target = unchecked(_monotonicTicks + request.Argument);
                    if (target < _monotonicTicks)
                    {
                        return EdgeIoResponse.Fail(ErrCodes.Overflow);
                    }

                    _monotonicTicks = target;
                    var bytes = new byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes, target);
                    return EdgeIoResponse.OkScalar(target, bytes);
                }

            case ClockCommand.GetUtcJulianDate:
                {
                    var reading = ReadUtcJulianDate();
                    return EdgeIoResponse.OkScalar(unchecked((ulong)reading.UtcJulianDate.JulianDayNumber), reading.Encode());
                }

            case ClockCommand.SetUtcCalibration:
                {
                    if (!UtcCalibrationRequest.TryDecode(request.Payload.Span, out var cal))
                    {
                        return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
                    }

                    long nextOffset;
                    try
                    {
                        nextOffset = checked(_calibrationOffsetNs + cal.OffsetNs);
                    }
                    catch (OverflowException)
                    {
                        return EdgeIoResponse.Fail(ErrCodes.Overflow);
                    }

                    _calibrationOffsetNs = nextOffset;
                    _slewPpm = cal.SlewPpm;
                    _status = cal.Status | ClockStatus.RtcValid;
                    _uncertaintyNs = (_status & ClockStatus.NetworkSynced) != 0 ? 500_000u : 1_000_000u;
                    var reading = ReadUtcJulianDate();
                    return EdgeIoResponse.OkScalar(unchecked((ulong)reading.UtcJulianDate.JulianDayNumber), reading.Encode());
                }

            default:
                return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }
    }
}
