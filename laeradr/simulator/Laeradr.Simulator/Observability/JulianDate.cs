using System.Globalization;

namespace Laeradr.Simulator.Observability;

/// <summary>
/// Pluggable UX calendar display projections backed by canonical Julian Date UTC timekeeping.
/// </summary>
public enum CalendarDisplayKind
{
    /// <summary>Proleptic Gregorian calendar in UTC (<c>YYYY-MM-DD HH:MM:SS UTC</c>).</summary>
    ProlepticGregorianUtc = 0,

    /// <summary>Decimal Julian Date (<c>JD 2461385.43990</c>).</summary>
    JulianDateDecimal = 1,

    /// <summary>Combined Proleptic Gregorian UTC + compact Julian Date readout.</summary>
    ProlepticGregorianWithJulianDate = 2,
}

/// <summary>
/// Proleptic Gregorian UTC calendar date/time breakdown (astronomical year numbering: year 0 = 1 BCE, -1 = 2 BCE).
/// </summary>
public readonly record struct ProlepticGregorianDateTime(
    long Year,
    int Month,
    int Day,
    int Hour,
    int Minute,
    int Second,
    long Nanosecond);

/// <summary>
/// Canonical Hermjoll wall-clock time unit: exact fixed-point split Julian Date
/// (<see cref="JulianDayNumber"/> integer days since noon UTC on January 1, 4713 BC proleptic Julian,
/// plus <see cref="DayFractionNs"/> exact nanoseconds since noon UTC in <c>[0, 86_400_000_000_000)</c>).
/// Preserves exact nanosecond precision across millennia without IEEE-754 floating-point drift.
/// </summary>
public readonly record struct JulianDate : IComparable<JulianDate>
{
    public const ulong NanosecondsPerSecond = 1_000_000_000UL;
    public const ulong NanosecondsPerMinute = 60UL * NanosecondsPerSecond;
    public const ulong NanosecondsPerHour = 3_600UL * NanosecondsPerSecond;
    public const ulong NanosecondsPerHalfDay = 43_200UL * NanosecondsPerSecond;
    public const ulong NanosecondsPerDay = 86_400UL * NanosecondsPerSecond;

    /// <summary>Julian Day Number at <c>1970-01-01T12:00:00Z</c> (JD 2440588.0).</summary>
    public const long UnixEpochNoonJdn = 2_440_588L;

    /// <summary>Julian Day Number at astronomical epoch <c>J2000.0</c> (<c>2000-01-01T12:00:00Z</c>, JD 2451545.0).</summary>
    public const long J2000Jdn = 2_451_545L;

    /// <summary>Unix epoch <c>1970-01-01T00:00:00Z</c> = JD 2440587.5.</summary>
    public static readonly JulianDate UnixEpoch = new(2_440_587L, NanosecondsPerHalfDay);

    /// <summary>Astronomical epoch <c>J2000.0</c> (<c>2000-01-01T12:00:00Z</c>) = JD 2451545.0.</summary>
    public static readonly JulianDate J2000 = new(J2000Jdn, 0UL);

    public JulianDate(long julianDayNumber, ulong dayFractionNs)
    {
        if (dayFractionNs >= NanosecondsPerDay)
        {
            var extraDays = (long)(dayFractionNs / NanosecondsPerDay);
            JulianDayNumber = checked(julianDayNumber + extraDays);
            DayFractionNs = dayFractionNs % NanosecondsPerDay;
        }
        else
        {
            JulianDayNumber = julianDayNumber;
            DayFractionNs = dayFractionNs;
        }
    }

    public long JulianDayNumber { get; }

    public ulong DayFractionNs { get; }

    /// <summary>Fractional part of the Julian day in <c>[0.0, 1.0)</c> elapsed since noon UTC.</summary>
    public double DayFraction => DayFractionNs / (double)NanosecondsPerDay;

    /// <summary>Decimal Julian Date (<c>JDN + DayFraction</c>).</summary>
    public double ToDecimalJulianDate() => JulianDayNumber + DayFraction;

    /// <summary>Constructs a <see cref="JulianDate"/> from a decimal Julian Date.</summary>
    public static JulianDate FromDecimalJulianDate(double decimalJulianDate)
    {
        if (!double.IsFinite(decimalJulianDate))
        {
            throw new ArgumentOutOfRangeException(nameof(decimalJulianDate), "Julian Date must be finite.");
        }

        var jdn = (long)Math.Floor(decimalJulianDate);
        var frac = decimalJulianDate - jdn;
        var fracNs = (ulong)Math.Clamp(Math.Round(frac * NanosecondsPerDay), 0.0, NanosecondsPerDay);
        return new JulianDate(jdn, fracNs);
    }

    /// <summary>Converts signed Unix nanoseconds since <c>1970-01-01T00:00:00Z</c> into exact <see cref="JulianDate"/>.</summary>
    public static JulianDate FromUnixNanoseconds(long unixNanoseconds)
    {
        const long nsPerDay = (long)NanosecondsPerDay;
        const long halfDay = (long)NanosecondsPerHalfDay;

        var days = Math.DivRem(unixNanoseconds, nsPerDay, out var rem);
        if (rem < 0)
        {
            rem += nsPerDay;
            days--;
        }

        // At 00:00 UTC, 12 hours have elapsed since the previous Julian day's noon (JDN = UnixEpochNoonJdn - 1 + days).
        var jdn = checked(UnixEpochNoonJdn - 1L + days);
        var fracNs = (ulong)rem + (ulong)halfDay;
        return new JulianDate(jdn, fracNs);
    }

    /// <summary>Converts signed Unix milliseconds since <c>1970-01-01T00:00:00Z</c> into exact <see cref="JulianDate"/>.</summary>
    public static JulianDate FromUnixMilliseconds(long unixMilliseconds)
    {
        const long msPerDay = 86_400_000L;
        var days = Math.DivRem(unixMilliseconds, msPerDay, out var remMs);
        if (remMs < 0)
        {
            remMs += msPerDay;
            days--;
        }

        var jdn = checked(UnixEpochNoonJdn - 1L + days);
        var fracNs = ((ulong)remMs * 1_000_000UL) + NanosecondsPerHalfDay;
        return new JulianDate(jdn, fracNs);
    }

    /// <summary>Converts a .NET <see cref="DateTimeOffset"/> (any offset, normalized to UTC) into exact <see cref="JulianDate"/>.</summary>
    public static JulianDate FromDateTimeOffset(DateTimeOffset dateTimeOffset)
    {
        var utcTicks = dateTimeOffset.UtcTicks; // 100 ns ticks since 0001-01-01T00:00:00Z
        var unixTicks = utcTicks - DateTimeOffset.UnixEpoch.Ticks;
        const long ticksPerDay = TimeSpan.TicksPerDay;
        var days = Math.DivRem(unixTicks, ticksPerDay, out var remTicks);
        if (remTicks < 0)
        {
            remTicks += ticksPerDay;
            days--;
        }

        var jdn = checked(UnixEpochNoonJdn - 1L + days);
        var fracNs = ((ulong)remTicks * 100UL) + NanosecondsPerHalfDay;
        return new JulianDate(jdn, fracNs);
    }

    /// <summary>Returns exact Unix nanoseconds since <c>1970-01-01T00:00:00Z</c> (throws <see cref="OverflowException"/> if outside <see cref="long"/> range).</summary>
    public long ToUnixNanoseconds()
    {
        var civilDaysSinceUnix = GetCivilDaysSinceUnixEpoch(out var utcTimeOfDayNs);
        return checked((civilDaysSinceUnix * (long)NanosecondsPerDay) + (long)utcTimeOfDayNs);
    }

    /// <summary>Returns whole Unix milliseconds since <c>1970-01-01T00:00:00Z</c>.</summary>
    public long ToUnixMilliseconds()
    {
        var civilDaysSinceUnix = GetCivilDaysSinceUnixEpoch(out var utcTimeOfDayNs);
        return checked((civilDaysSinceUnix * 86_400_000L) + (long)(utcTimeOfDayNs / 1_000_000UL));
    }

    /// <summary>Converts to a UTC <see cref="DateTimeOffset"/> (100 ns resolution, within .NET <see cref="DateTimeOffset"/> bounds).</summary>
    public DateTimeOffset ToDateTimeOffset()
    {
        var civilDaysSinceUnix = GetCivilDaysSinceUnixEpoch(out var utcTimeOfDayNs);
        var utcTicks = checked(DateTimeOffset.UnixEpoch.Ticks + (civilDaysSinceUnix * TimeSpan.TicksPerDay) + (long)(utcTimeOfDayNs / 100UL));
        return new DateTimeOffset(utcTicks, TimeSpan.Zero);
    }

    /// <summary>Adds a signed nanosecond delta cleanly across Julian day boundaries.</summary>
    public JulianDate AddNanoseconds(long deltaNanoseconds)
    {
        const long nsPerDay = (long)NanosecondsPerDay;
        var dDays = Math.DivRem(deltaNanoseconds, nsPerDay, out var remNs);
        var signedFrac = (long)DayFractionNs + remNs;
        if (signedFrac < 0)
        {
            signedFrac += nsPerDay;
            dDays--;
        }
        else if (signedFrac >= nsPerDay)
        {
            signedFrac -= nsPerDay;
            dDays++;
        }

        return new JulianDate(checked(JulianDayNumber + dDays), (ulong)signedFrac);
    }

    /// <summary>
    /// Converts this Julian Date to exact Proleptic Gregorian UTC using Howard Hinnant's O(1) civil-from-days algorithm
    /// (accurate for all positive, zero, and negative astronomical years).
    /// </summary>
    public ProlepticGregorianDateTime ToProlepticGregorianUtc()
    {
        var z = GetCivilDaysSinceUnixEpoch(out var utcTimeOfDayNs) + 719_468L;
        var era = (z >= 0 ? z : z - 146_096L) / 146_097L;
        var doe = (ulong)(z - (era * 146_097L)); // [0, 146096]
        var yoe = (doe - (doe / 1_460UL) + (doe / 36_524UL) - (doe / 146_096UL)) / 365UL; // [0, 399]
        var y = (long)yoe + (era * 400L);
        var doy = doe - ((365UL * yoe) + (yoe / 4UL) - (yoe / 100UL)); // [0, 365]
        var mp = ((5UL * doy) + 2UL) / 153UL; // [0, 11]
        var d = (int)(doy - (((153UL * mp) + 2UL) / 5UL) + 1UL); // [1, 31]
        var m = (int)(mp < 10UL ? mp + 3UL : mp - 9UL); // [1, 12]
        if (m <= 2)
        {
            y++;
        }

        var hour = (int)(utcTimeOfDayNs / NanosecondsPerHour);
        var remAfterHour = utcTimeOfDayNs % NanosecondsPerHour;
        var minute = (int)(remAfterHour / NanosecondsPerMinute);
        var remAfterMinute = remAfterHour % NanosecondsPerMinute;
        var second = (int)(remAfterMinute / NanosecondsPerSecond);
        var nanosecond = (long)(remAfterMinute % NanosecondsPerSecond);

        return new ProlepticGregorianDateTime(y, m, d, hour, minute, second, nanosecond);
    }

    /// <summary>
    /// Constructs an exact <see cref="JulianDate"/> from a Proleptic Gregorian UTC date and time
    /// using Howard Hinnant's O(1) days-from-civil algorithm.
    /// </summary>
    public static JulianDate FromProlepticGregorianUtc(
        long year,
        int month,
        int day,
        int hour = 0,
        int minute = 0,
        int second = 0,
        long nanosecond = 0)
    {
        if (month is < 1 or > 12)
        {
            throw new ArgumentOutOfRangeException(nameof(month), "Month must be in [1, 12].");
        }

        var maxDay = DaysInProlepticGregorianMonth(year, month);
        if (day < 1 || day > maxDay)
        {
            throw new ArgumentOutOfRangeException(nameof(day), $"Day must be in [1, {maxDay}] for {year}-{month:D2}.");
        }

        if (hour is < 0 or > 23)
        {
            throw new ArgumentOutOfRangeException(nameof(hour), "Hour must be in [0, 23].");
        }

        if (minute is < 0 or > 59)
        {
            throw new ArgumentOutOfRangeException(nameof(minute), "Minute must be in [0, 59].");
        }

        if (second is < 0 or > 59)
        {
            throw new ArgumentOutOfRangeException(nameof(second), "Second must be in [0, 59].");
        }

        if (nanosecond is < 0 or >= (long)NanosecondsPerSecond)
        {
            throw new ArgumentOutOfRangeException(nameof(nanosecond), "Nanosecond must be in [0, 999_999_999].");
        }

        var y = month <= 2 ? year - 1L : year;
        var era = (y >= 0 ? y : y - 399L) / 400L;
        var yoe = (ulong)(y - (era * 400L)); // [0, 399]
        var mp = (ulong)(month > 2 ? month - 3 : month + 9); // [0, 11]
        var doy = (((153UL * mp) + 2UL) / 5UL) + (ulong)day - 1UL; // [0, 365]
        var doe = (yoe * 365UL) + (yoe / 4UL) - (yoe / 100UL) + doy; // [0, 146096]
        var civilDaysSinceUnix = (era * 146_097L) + (long)doe - 719_468L;

        var utcTimeOfDayNs = ((ulong)hour * NanosecondsPerHour)
            + ((ulong)minute * NanosecondsPerMinute)
            + ((ulong)second * NanosecondsPerSecond)
            + (ulong)nanosecond;

        var jdn = checked(UnixEpochNoonJdn - 1L + civilDaysSinceUnix);
        return new JulianDate(jdn, utcTimeOfDayNs + NanosecondsPerHalfDay);
    }

    public int CompareTo(JulianDate other)
    {
        var dayCmp = JulianDayNumber.CompareTo(other.JulianDayNumber);
        return dayCmp != 0 ? dayCmp : DayFractionNs.CompareTo(other.DayFractionNs);
    }

    public static bool operator <(JulianDate left, JulianDate right) => left.CompareTo(right) < 0;

    public static bool operator <=(JulianDate left, JulianDate right) => left.CompareTo(right) <= 0;

    public static bool operator >(JulianDate left, JulianDate right) => left.CompareTo(right) > 0;

    public static bool operator >=(JulianDate left, JulianDate right) => left.CompareTo(right) >= 0;

    public override string ToString() => CalendarFormatters.Format(this, CalendarDisplayKind.JulianDateDecimal);

    private static int DaysInProlepticGregorianMonth(long year, int month) => month switch
    {
        1 or 3 or 5 or 7 or 8 or 10 or 12 => 31,
        4 or 6 or 9 or 11 => 30,
        2 => ((year % 4L == 0L) && (year % 100L != 0L || year % 400L == 0L)) ? 29 : 28,
        _ => 0,
    };

    private long GetCivilDaysSinceUnixEpoch(out ulong utcTimeOfDayNs)
    {
        if (DayFractionNs >= NanosecondsPerHalfDay)
        {
            utcTimeOfDayNs = DayFractionNs - NanosecondsPerHalfDay;
            return checked(JulianDayNumber + 1L - UnixEpochNoonJdn);
        }

        utcTimeOfDayNs = DayFractionNs + NanosecondsPerHalfDay;
        return checked(JulianDayNumber - UnixEpochNoonJdn);
    }
}

/// <summary>
/// Pluggable calendar projection contract for formatting canonical <see cref="JulianDate"/> values in UX displays.
/// </summary>
public interface ICalendarFormatter
{
    CalendarDisplayKind Kind { get; }

    string DisplayName { get; }

    bool TryFormat(JulianDate julianDate, Span<char> destination, out int charsWritten);

    string Format(JulianDate julianDate);
}

/// <summary>
/// Built-in zero-allocation calendar formatters projecting canonical <see cref="JulianDate"/> UTC
/// into Proleptic Gregorian UTC or Decimal Julian Date strings.
/// </summary>
public static class CalendarFormatters
{
    public static CalendarDisplayKind NextDisplayKind(CalendarDisplayKind current) => current switch
    {
        CalendarDisplayKind.ProlepticGregorianUtc => CalendarDisplayKind.JulianDateDecimal,
        CalendarDisplayKind.JulianDateDecimal => CalendarDisplayKind.ProlepticGregorianWithJulianDate,
        _ => CalendarDisplayKind.ProlepticGregorianUtc,
    };

    public static string GetDisplayName(CalendarDisplayKind kind) => kind switch
    {
        CalendarDisplayKind.ProlepticGregorianUtc => "Proleptic Gregorian (UTC)",
        CalendarDisplayKind.JulianDateDecimal => "Julian Date (JD)",
        CalendarDisplayKind.ProlepticGregorianWithJulianDate => "Gregorian UTC + JD",
        _ => "Proleptic Gregorian (UTC)",
    };

    /// <summary>
    /// Formats <paramref name="julianDate"/> into <paramref name="destination"/> with zero heap allocations.
    /// </summary>
    public static bool TryFormat(JulianDate julianDate, CalendarDisplayKind kind, Span<char> destination, out int charsWritten) =>
        kind switch
        {
            CalendarDisplayKind.JulianDateDecimal => TryFormatDecimalJulianDate(julianDate, destination, out charsWritten),
            CalendarDisplayKind.ProlepticGregorianWithJulianDate => TryFormatCombined(julianDate, destination, out charsWritten),
            _ => TryFormatProlepticGregorianUtc(julianDate, destination, out charsWritten),
        };

    public static string Format(JulianDate julianDate, CalendarDisplayKind kind = CalendarDisplayKind.ProlepticGregorianUtc)
    {
        Span<char> buf = stackalloc char[64];
        return TryFormat(julianDate, kind, buf, out var written)
            ? new string(buf[..written])
            : string.Empty;
    }

    public static bool TryFormatProlepticGregorianUtc(JulianDate julianDate, Span<char> destination, out int charsWritten)
    {
        var dt = julianDate.ToProlepticGregorianUtc();
        var pos = 0;

        if (!TryWriteYear(dt.Year, destination, ref pos) ||
            !TryWriteChar('-', destination, ref pos) ||
            !TryWriteTwoDigits(dt.Month, destination, ref pos) ||
            !TryWriteChar('-', destination, ref pos) ||
            !TryWriteTwoDigits(dt.Day, destination, ref pos) ||
            !TryWriteChar(' ', destination, ref pos) ||
            !TryWriteTwoDigits(dt.Hour, destination, ref pos) ||
            !TryWriteChar(':', destination, ref pos) ||
            !TryWriteTwoDigits(dt.Minute, destination, ref pos) ||
            !TryWriteChar(':', destination, ref pos) ||
            !TryWriteTwoDigits(dt.Second, destination, ref pos) ||
            !TryWriteLiteral(" UTC", destination, ref pos))
        {
            charsWritten = 0;
            return false;
        }

        charsWritten = pos;
        return true;
    }

    public static bool TryFormatDecimalJulianDate(JulianDate julianDate, Span<char> destination, out int charsWritten)
    {
        // Format JD with 5 exact fixed-point decimal places (~0.86 s resolution, zero float rounding drift).
        var scaledFrac = (int)((julianDate.DayFractionNs * 100_000UL) / JulianDate.NanosecondsPerDay);
        var jdn = julianDate.JulianDayNumber;
        if (scaledFrac >= 100_000)
        {
            scaledFrac = 0;
            jdn++;
        }

        var pos = 0;
        if (!TryWriteLiteral("JD ", destination, ref pos) ||
            !jdn.TryFormat(destination[pos..], out var jdnChars, provider: CultureInfo.InvariantCulture))
        {
            charsWritten = 0;
            return false;
        }

        pos += jdnChars;
        if (!TryWriteChar('.', destination, ref pos) ||
            !TryWriteFiveDigits(scaledFrac, destination, ref pos))
        {
            charsWritten = 0;
            return false;
        }

        charsWritten = pos;
        return true;
    }

    private static bool TryFormatCombined(JulianDate julianDate, Span<char> destination, out int charsWritten)
    {
        var dt = julianDate.ToProlepticGregorianUtc();
        var pos = 0;
        if (!TryWriteTwoDigits(dt.Hour, destination, ref pos) ||
            !TryWriteChar(':', destination, ref pos) ||
            !TryWriteTwoDigits(dt.Minute, destination, ref pos) ||
            !TryWriteChar(':', destination, ref pos) ||
            !TryWriteTwoDigits(dt.Second, destination, ref pos) ||
            !TryWriteLiteral("Z | ", destination, ref pos) ||
            !TryFormatDecimalJulianDate(julianDate, destination[pos..], out var jdChars))
        {
            charsWritten = 0;
            return false;
        }

        charsWritten = pos + jdChars;
        return true;
    }

    private static bool TryWriteYear(long year, Span<char> dst, ref int pos)
    {
        if (year < 0)
        {
            if (!TryWriteChar('-', dst, ref pos))
            {
                return false;
            }

            year = Math.Abs(year);
        }

        if (year < 10_000)
        {
            if (pos + 4 > dst.Length)
            {
                return false;
            }

            var y = (int)year;
            dst[pos++] = (char)('0' + ((y / 1000) % 10));
            dst[pos++] = (char)('0' + ((y / 100) % 10));
            dst[pos++] = (char)('0' + ((y / 10) % 10));
            dst[pos++] = (char)('0' + (y % 10));
            return true;
        }

        if (!year.TryFormat(dst[pos..], out var written, provider: CultureInfo.InvariantCulture))
        {
            return false;
        }

        pos += written;
        return true;
    }

    private static bool TryWriteTwoDigits(int value, Span<char> dst, ref int pos)
    {
        if (pos + 2 > dst.Length)
        {
            return false;
        }

        dst[pos++] = (char)('0' + ((value / 10) % 10));
        dst[pos++] = (char)('0' + (value % 10));
        return true;
    }

    private static bool TryWriteFiveDigits(int value, Span<char> dst, ref int pos)
    {
        if (pos + 5 > dst.Length)
        {
            return false;
        }

        dst[pos++] = (char)('0' + ((value / 10_000) % 10));
        dst[pos++] = (char)('0' + ((value / 1_000) % 10));
        dst[pos++] = (char)('0' + ((value / 100) % 10));
        dst[pos++] = (char)('0' + ((value / 10) % 10));
        dst[pos++] = (char)('0' + (value % 10));
        return true;
    }

    private static bool TryWriteChar(char c, Span<char> dst, ref int pos)
    {
        if (pos >= dst.Length)
        {
            return false;
        }

        dst[pos++] = c;
        return true;
    }

    private static bool TryWriteLiteral(ReadOnlySpan<char> literal, Span<char> dst, ref int pos)
    {
        if (pos + literal.Length > dst.Length)
        {
            return false;
        }

        literal.CopyTo(dst[pos..]);
        pos += literal.Length;
        return true;
    }
}
