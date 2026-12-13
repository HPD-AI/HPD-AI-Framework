using System.Globalization;
using System.Text;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Graph.Core.Expressions;

/// <summary>
/// An ISO 8601 duration: calendar months (years count 12), days (weeks count 7) and a time. Months and days are
/// calendar units: one month after January 31 is February's last day, and one day after 09:00 on the eve of a DST change
/// in a zone is 09:00 the next day.
/// </summary>
public readonly record struct IsoDuration(int Months, long Days, TimeSpan Time)
{
    /// <summary>Whether the duration has a fixed length: no months.</summary>
    public bool IsFixed => Months == 0;

    /// <summary>The fixed length, counting a day as 24 hours.</summary>
    public TimeSpan Length => IsFixed
        ? TimeSpan.FromDays(Days) + Time
        : throw new ExpressionException(ExpressionErrorCode.InvalidArgument, $"{this} has months, which have no fixed length.");

    public static IsoDuration From(TimeSpan time) =>
        new(0, time.Days, time - TimeSpan.FromDays(time.Days));

    public IsoDuration Negate() => new(-Months, -Days, -Time);

    public IsoDuration Add(IsoDuration other) =>
        new(checked(Months + other.Months), checked(Days + other.Days), Time + other.Time);

    /// <summary>
    /// Durations order when both have no months (by their length) or both are whole months; otherwise they are not
    /// comparable, since a month has no fixed number of days.
    /// </summary>
    public int CompareTo(IsoDuration other)
    {
        if (IsFixed && other.IsFixed)
            return Length.CompareTo(other.Length);
        if (Days == 0 && Time == TimeSpan.Zero && other.Days == 0 && other.Time == TimeSpan.Zero)
            return Months.CompareTo(other.Months);
        throw new ExpressionException(ExpressionErrorCode.InvalidArgument,
            $"{this} and {other} cannot be compared: a month has no fixed number of days.");
    }

    /// <summary>Reads ISO 8601: <c>[-]P[nY][nM][nW][nD][T[nH][nM][n[.f]S]]</c>.</summary>
    public static bool TryParse(string? text, out IsoDuration duration)
    {
        duration = default;
        if (string.IsNullOrEmpty(text))
            return false;
        var index = 0;
        var negative = text[0] == '-';
        if (negative || text[0] == '+')
            index++;
        if (index >= text.Length || text[index] != 'P')
            return false;
        index++;
        long months = 0, days = 0;
        var time = TimeSpan.Zero;
        var inTime = false;
        var any = false;
        var lastOrder = -1;
        while (index < text.Length)
        {
            if (text[index] == 'T')
            {
                if (inTime)
                    return false;
                inTime = true;
                index++;
                if (index >= text.Length)
                    return false;
                continue;
            }
            var start = index;
            while (index < text.Length && (char.IsAsciiDigit(text[index]) || text[index] is '.' or ','))
                index++;
            if (index == start || index >= text.Length)
                return false;
            var number = text[start..index].Replace(',', '.');
            var unit = text[index++];
            var order = (inTime, unit) switch
            {
                (false, 'Y') => 0, (false, 'M') => 1, (false, 'W') => 2, (false, 'D') => 3,
                (true, 'H') => 4, (true, 'M') => 5, (true, 'S') => 6,
                _ => -1
            };
            if (order <= lastOrder)
                return false;
            lastOrder = order;
            if (order != 6 && number.Contains('.'))
                return false;
            if (order == 6)
            {
                if (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
                    seconds > 1e12m)
                    return false;
                time += TimeSpan.FromTicks((long)decimal.Round(seconds * TimeSpan.TicksPerSecond));
                any = true;
                continue;
            }
            if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value > 1_000_000_000)
                return false;
            switch (order)
            {
                case 0: months += value * 12; break;
                case 1: months += value; break;
                case 2: days += value * 7; break;
                case 3: days += value; break;
                case 4: time += TimeSpan.FromHours(value); break;
                case 5: time += TimeSpan.FromMinutes(value); break;
            }
            any = true;
        }
        if (!any || months > int.MaxValue)
            return false;
        duration = new IsoDuration((int)months, days, time);
        if (negative)
            duration = duration.Negate();
        return true;
    }

    /// <summary>
    /// Canonical ISO 8601: years and months, days, then hours, minutes and seconds (<c>P1Y2M3DT4H5M6.5S</c>);
    /// <c>PT0S</c> for zero; a leading minus when every part is negative.
    /// </summary>
    public override string ToString()
    {
        if (Months == 0 && Days == 0 && Time == TimeSpan.Zero)
            return "PT0S";
        var negative = Months <= 0 && Days <= 0 && Time <= TimeSpan.Zero;
        var (months, days, time) = negative ? (-Months, -Days, -Time) : (Months, Days, Time);
        var builder = new StringBuilder(negative ? "-P" : "P");
        if (months / 12 != 0)
            builder.Append(months / 12).Append('Y');
        if (months % 12 != 0)
            builder.Append(months % 12).Append('M');
        if (days != 0)
            builder.Append(days).Append('D');
        if (time != TimeSpan.Zero)
        {
            builder.Append('T');
            var hours = (long)time.TotalHours;
            if (hours != 0)
                builder.Append(hours).Append('H');
            if (time.Minutes != 0)
                builder.Append(time.Minutes).Append('M');
            var seconds = time - TimeSpan.FromHours(hours) - TimeSpan.FromMinutes(time.Minutes);
            if (seconds != TimeSpan.Zero)
                builder.Append(ExactNumber.Create(seconds.Ticks, 7).ToString()).Append('S');
        }
        return builder.ToString();
    }
}

/// <summary>
/// An instant seen in an IANA time zone: calendar arithmetic (<c>dateAdd</c> of days or months, <c>startOf</c>)
/// follows the zone's wall clock, across DST changes. Written as ISO 8601 with the offset and the zone in brackets
/// (RFC 9557): <c>2026-03-08T09:00:00-04:00[America/New_York]</c>.
/// </summary>
public readonly record struct ZonedDateTime(DateTimeOffset Instant, TimeZoneInfo Zone)
{
    public override string ToString() => $"{Instant.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture)}[{Zone.Id}]";
}

/// <summary>Reading, writing and calendar arithmetic of dates, date-times and durations.</summary>
internal static class DateValues
{
    private static readonly string[] DateTimeFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm"
    ];

    /// <summary>Reads an ISO 8601 date-time; one without an offset is UTC.</summary>
    internal static bool TryParseDateTime(string text, out DateTimeOffset value) =>
        DateTimeOffset.TryParseExact(text, DateTimeFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out value);

    internal static bool TryParseDate(string text, out DateOnly value) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    internal static string Write(DateTimeOffset value) =>
        value.Offset == TimeSpan.Zero
            ? value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)
            : value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);

    internal static string Write(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A date-time value as an instant: one without an offset is UTC.</summary>
    internal static DateTimeOffset Instant(object value) => value switch
    {
        ZonedDateTime zoned => zoned.Instant,
        DateTimeOffset offset => offset,
        DateTime { Kind: DateTimeKind.Unspecified } time => new DateTimeOffset(time, TimeSpan.Zero),
        DateTime time => new DateTimeOffset(time.ToUniversalTime(), TimeSpan.Zero),
        _ => throw new InvalidOperationException($"{value} is not a date-time.")
    };

    internal static IsoDuration Duration(object value) => value switch
    {
        IsoDuration duration => duration,
        TimeSpan time => IsoDuration.From(time),
        _ => throw new InvalidOperationException($"{value} is not a duration.")
    };

    internal static TimeZoneInfo Zone(string id, OperatorCall call)
    {
        if (string.Equals(id, "UTC", StringComparison.OrdinalIgnoreCase))
            return TimeZoneInfo.Utc;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{id}' is not an IANA time zone this system knows.");
        }
    }

    /// <summary>The wall-clock time of a date-time: in its zone, or at its offset.</summary>
    internal static DateTime Local(object value) => value switch
    {
        ZonedDateTime zoned => TimeZoneInfo.ConvertTime(zoned.Instant, zoned.Zone).DateTime,
        _ => Instant(value).DateTime
    };

    /// <summary>A date-time with the same zone or offset as <paramref name="like"/>, at a wall-clock time.</summary>
    internal static object WithLocal(object like, DateTime local) => like switch
    {
        ZonedDateTime zoned => new ZonedDateTime(Resolve(local, zoned.Zone), zoned.Zone),
        _ => new DateTimeOffset(local, Instant(like).Offset)
    };

    /// <summary>
    /// The instant of a wall-clock time in a zone. A time in a DST gap moves forward by the gap; an ambiguous time
    /// takes the earlier offset.
    /// </summary>
    internal static DateTimeOffset Resolve(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            var before = zone.GetUtcOffset(local.AddHours(-3));
            return new DateTimeOffset(local - before, TimeSpan.Zero).ToOffset(zone.GetUtcOffset(local.AddHours(3)));
        }
        if (zone.IsAmbiguousTime(local))
            return new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max());
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>
    /// A date-time plus a duration: months, then days on the wall clock (month ends clamp: January 31 plus a month is
    /// February 28 or 29), then the time as elapsed time.
    /// </summary>
    internal static object AddTo(object dateTime, IsoDuration duration)
    {
        var shifted = dateTime;
        if (duration.Months != 0 || duration.Days != 0)
            shifted = WithLocal(dateTime, Local(dateTime).AddMonths(duration.Months).AddDays(duration.Days));
        if (duration.Time == TimeSpan.Zero)
            return shifted;
        return shifted switch
        {
            ZonedDateTime zoned => new ZonedDateTime(
                TimeZoneInfo.ConvertTime(zoned.Instant + duration.Time, zoned.Zone), zoned.Zone),
            _ => Instant(shifted) + duration.Time
        };
    }

    internal static DateOnly AddTo(DateOnly date, IsoDuration duration, OperatorCall call) =>
        duration.Time == TimeSpan.Zero
            ? date.AddMonths(duration.Months).AddDays(checked((int)duration.Days))
            : throw call.Error(ExpressionErrorCode.InvalidArgument, $"A date moves by days, months and years; {duration} has a time.");

    /// <summary>A value as a date-time in a zone, when one is given.</summary>
    internal static object InZone(object dateTime, TimeZoneInfo zone) =>
        new ZonedDateTime(TimeZoneInfo.ConvertTime(Instant(dateTime), zone), zone);
}
