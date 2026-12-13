using System.Globalization;
using HPD.Graph.Abstractions.Expressions;
using static HPD.Graph.Core.Expressions.ExpressionValues;

namespace HPD.Graph.Core.Expressions;

/// <summary>Arithmetic on dates and durations, and the date operators.</summary>
internal static partial class BuiltInOperators
{
    private static object Add(OperatorCall call)
    {
        var kinds = Enumerable.Range(0, call.Count).Select(call.Kind).ToList();
        if (kinds.All(kind => kind == Kind.Number))
            return Fold(call, (sum, next) => sum + next);
        if (kinds.Skip(1).Any(kind => kind != Kind.Duration))
            throw call.Error(ExpressionErrorCode.TypeMismatch,
                "'add' sums numbers, or adds durations to a date, a date-time or a duration.");
        var total = Enumerable.Range(1, call.Count - 1)
            .Aggregate(new IsoDuration(), (sum, index) => sum.Add(DateValues.Duration(call.Value(index)!)));
        return Shift(call, call.Value(0)!, total);
    }

    private static object Sub(OperatorCall call)
    {
        var (left, right) = (call.Kind(0), call.Kind(1));
        switch (left, right)
        {
            case (Kind.Number, Kind.Number):
                return call.Result(call.Number(0) - call.Number(1));
            case (Kind.DateTime or Kind.Date or Kind.Duration, Kind.Duration):
                return Shift(call, call.Value(0)!, DateValues.Duration(call.Value(1)!).Negate());
            case (Kind.DateTime, Kind.DateTime):
                return IsoDuration.From(DateValues.Instant(call.Value(0)!) - DateValues.Instant(call.Value(1)!));
            case (Kind.Date, Kind.Date):
                return new IsoDuration(0, ((DateOnly)call.Value(0)!).DayNumber - ((DateOnly)call.Value(1)!).DayNumber, TimeSpan.Zero);
            default:
                throw call.Error(ExpressionErrorCode.TypeMismatch,
                    $"'sub' does not take {Describe(left)} minus {Describe(right)}.");
        }
    }

    private static object Mul(OperatorCall call)
    {
        var kinds = Enumerable.Range(0, call.Count).Select(call.Kind).ToList();
        if (kinds.All(kind => kind == Kind.Number))
            return Fold(call, (product, next) => product * next);
        if (kinds.Count(kind => kind == Kind.Duration) != 1)
            throw call.Error(ExpressionErrorCode.TypeMismatch, "'mul' multiplies numbers, or one duration by numbers.");
        var factor = Enumerable.Range(0, call.Count).Where(index => kinds[index] == Kind.Number)
            .Aggregate(ExactNumber.One, (product, index) => call.Result(product * call.Number(index)));
        return Scale(call, DateValues.Duration(call.Value(kinds.IndexOf(Kind.Duration))!), factor);
    }

    private static object Div(OperatorCall call)
    {
        switch (call.Kind(0), call.Kind(1))
        {
            case (Kind.Number, Kind.Number):
                return call.Result(call.Number(0).Divide(call.Number(1)));
            case (Kind.Duration, Kind.Number):
                var divisor = call.Number(1);
                return divisor.IsZero ? throw new DivideByZeroException() : Scale(call, DateValues.Duration(call.Value(0)!), ExactNumber.One.Divide(divisor));
            case (Kind.Duration, Kind.Duration):
                var (dividend, by) = (DateValues.Duration(call.Value(0)!).Length, DateValues.Duration(call.Value(1)!).Length);
                return by == TimeSpan.Zero ? throw new DivideByZeroException() : call.Result(((ExactNumber)dividend.Ticks).Divide(by.Ticks));
            case var (left, right):
                throw call.Error(ExpressionErrorCode.TypeMismatch, $"'div' does not take {Describe(left)} divided by {Describe(right)}.");
        }
    }

    // A date, date-time or duration moved by a duration.
    private static object Shift(OperatorCall call, object value, IsoDuration by) => KindOf(value) switch
    {
        Kind.DateTime => DateValues.AddTo(value, by),
        Kind.Date => DateValues.AddTo((DateOnly)value, by, call),
        Kind.Duration => DateValues.Duration(value).Add(by),
        var kind => throw call.Error(ExpressionErrorCode.TypeMismatch, $"A duration is not added to {Describe(kind)}.")
    };

    // A duration times a number: months and days stay whole; the time is rounded to the 100-nanosecond tick.
    private static IsoDuration Scale(OperatorCall call, IsoDuration duration, ExactNumber factor)
    {
        static bool Whole(ExactNumber number, out long value)
        {
            value = 0;
            if (!number.TryGetInteger(out var integer) || integer < long.MinValue || integer > long.MaxValue)
                return false;
            value = (long)integer;
            return true;
        }

        if (!Whole(factor * duration.Months, out var months) || !Whole(factor * duration.Days, out var days) ||
            months is < int.MinValue or > int.MaxValue)
            throw call.Error(ExpressionErrorCode.InvalidArgument,
                $"{duration} times {factor} is not a whole number of months and days.");
        var ticks = (factor * duration.Time.Ticks).Round(0, NumberRounding.HalfAwayFromZero);
        return Whole(ticks, out var time)
            ? new IsoDuration((int)months, days, TimeSpan.FromTicks(time))
            : throw call.Error(ExpressionErrorCode.NumberOutOfRange, $"{duration} times {factor} is too long.");
    }

    private static DateTimeOffset NowOf(OperatorCall call) =>
        call.Scope.Now ?? throw call.Error(ExpressionErrorCode.InvalidArgument,
            "'now' is the start time of a running execution, and this expression runs outside one.");

    private static object Today(OperatorCall call)
    {
        var now = NowOf(call);
        var local = call.Count > 0 ? DateValues.Local(DateValues.InZone(now, DateValues.Zone(call.Text(0), call))) : now.UtcDateTime;
        return DateOnly.FromDateTime(local);
    }

    private static object ToDate(OperatorCall call) => call.Kind(0) switch
    {
        Kind.Date => call.Value(0)!,
        Kind.DateTime => DateOnly.FromDateTime(DateValues.Local(call.Value(0)!)),
        _ => DateValues.TryParseDate(call.Text(0), out var date)
            ? date
            : throw call.Error(ExpressionErrorCode.InvalidArgument, $"\"{call.Text(0)}\" is not an ISO 8601 date (2026-12-13).")
    };

    private static object ToDateTime(OperatorCall call) => call.Kind(0) switch
    {
        Kind.DateTime => call.Value(0)!,
        Kind.Date => new DateTimeOffset(((DateOnly)call.Value(0)!).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
        _ => DateValues.TryParseDateTime(call.Text(0), out var dateTime)
            ? dateTime
            : throw call.Error(ExpressionErrorCode.InvalidArgument,
                $"\"{call.Text(0)}\" is not an ISO 8601 date-time (2026-12-13T09:00:00Z).")
    };

    private static IsoDuration DurationOf(OperatorCall call, int index) => call.Kind(index) == Kind.Duration
        ? DateValues.Duration(call.Value(index)!)
        : IsoDuration.TryParse(call.Text(index), out var duration)
            ? duration
            : throw call.Error(ExpressionErrorCode.InvalidArgument, $"\"{call.Text(index)}\" is not an ISO 8601 duration (P7D, PT30M).");

    private static object DateShift(OperatorCall call, bool subtract)
    {
        var duration = DurationOf(call, 1);
        return Shift(call, call.Value(0)!, subtract ? duration.Negate() : duration);
    }

    private static object DateDiff(OperatorCall call)
    {
        var (first, second) = (call.Value(0)!, call.Value(1)!);
        if (KindOf(first) != KindOf(second))
            throw call.Error(ExpressionErrorCode.TypeMismatch, "'dateDiff' compares two dates or two date-times.");
        var unit = call.Text(2);
        var isDate = KindOf(first) == Kind.Date;
        var (from, to) = isDate
            ? (((DateOnly)first).ToDateTime(TimeOnly.MinValue), ((DateOnly)second).ToDateTime(TimeOnly.MinValue))
            : (DateValues.Local(first), DateValues.Local(second));
        if (unit is "years" or "quarters" or "months")
        {
            var months = (to.Year - from.Year) * 12 + to.Month - from.Month;
            // A month counts once its day and time are reached.
            var reached = from.AddMonths(months);
            if (months > 0 && reached > to)
                months--;
            else if (months < 0 && reached < to)
                months++;
            return (ExactNumber)(unit switch { "years" => months / 12, "quarters" => months / 3, _ => months });
        }
        var elapsed = isDate ? to - from : DateValues.Instant(second) - DateValues.Instant(first);
        var ticksPerUnit = unit switch
        {
            "weeks" => TimeSpan.TicksPerDay * 7,
            "days" => TimeSpan.TicksPerDay,
            "hours" when !isDate => TimeSpan.TicksPerHour,
            "minutes" when !isDate => TimeSpan.TicksPerMinute,
            "seconds" when !isDate => TimeSpan.TicksPerSecond,
            "milliseconds" when !isDate => TimeSpan.TicksPerMillisecond,
            _ => throw call.Error(ExpressionErrorCode.InvalidArgument,
                $"'{unit}' is not a unit of a {(isDate ? "date" : "date-time")} difference: years, quarters, months, weeks, days" +
                (isDate ? "." : ", hours, minutes, seconds or milliseconds."))
        };
        // Days follow the wall clock of a zoned date-time, so a day across a DST change is one day.
        if (!isDate && unit is "days" or "weeks" && first is ZonedDateTime)
            elapsed = to - from;
        return (ExactNumber)(elapsed.Ticks / ticksPerUnit);
    }

    // The value, as a date-time in a zone when one is given.
    private static object Zoned(OperatorCall call, int zoneIndex)
    {
        var value = call.Value(0)!;
        if (call.Count <= zoneIndex)
            return value;
        return KindOf(value) == Kind.DateTime
            ? DateValues.InZone(value, DateValues.Zone(call.Text(zoneIndex), call))
            : throw call.Error(ExpressionErrorCode.InvalidArgument, "A time zone applies to a date-time, not a date.");
    }

    private static object DatePart(OperatorCall call)
    {
        var value = Zoned(call, 2);
        var isDate = KindOf(value) == Kind.Date;
        var local = isDate ? ((DateOnly)value).ToDateTime(TimeOnly.MinValue) : DateValues.Local(value);
        var part = call.Text(1);
        return (ExactNumber)(part switch
        {
            "year" => local.Year,
            "quarter" => (local.Month - 1) / 3 + 1,
            "month" => local.Month,
            "day" => local.Day,
            "weekday" => local.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)local.DayOfWeek,
            "dayOfYear" => local.DayOfYear,
            "isoWeek" => ISOWeek.GetWeekOfYear(local),
            "hour" when !isDate => local.Hour,
            "minute" when !isDate => local.Minute,
            "second" when !isDate => local.Second,
            "millisecond" when !isDate => local.Millisecond,
            _ => throw call.Error(ExpressionErrorCode.InvalidArgument,
                $"'{part}' is not a part of a {(isDate ? "date" : "date-time")}.")
        });
    }

    private static object Boundary(OperatorCall call, bool end)
    {
        var value = Zoned(call, 2);
        var unit = call.Text(1);
        var isDate = KindOf(value) == Kind.Date;
        var local = isDate ? ((DateOnly)value).ToDateTime(TimeOnly.MinValue) : DateValues.Local(value);
        var start = unit switch
        {
            "day" => local.Date,
            "week" => local.Date.AddDays(-(((int)local.DayOfWeek + 6) % 7)),
            "month" => new DateTime(local.Year, local.Month, 1),
            "quarter" => new DateTime(local.Year, (local.Month - 1) / 3 * 3 + 1, 1),
            "year" => new DateTime(local.Year, 1, 1),
            _ => throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{unit}' is not day, week, month, quarter or year.")
        };
        var next = unit switch
        {
            "day" => start.AddDays(1),
            "week" => start.AddDays(7),
            "month" => start.AddMonths(1),
            "quarter" => start.AddMonths(3),
            _ => start.AddYears(1)
        };
        if (isDate)
            return DateOnly.FromDateTime(end ? next.AddDays(-1) : start);
        if (!end)
            return DateValues.WithLocal(value, start);
        // The last tick before the next period starts, as an instant.
        var following = DateValues.WithLocal(value, next);
        return following is ZonedDateTime zoned
            ? new ZonedDateTime(TimeZoneInfo.ConvertTime(zoned.Instant.AddTicks(-1), zoned.Zone), zoned.Zone)
            : DateValues.Instant(following).AddTicks(-1);
    }

    private static object ToUnix(OperatorCall call)
    {
        var ticks = DateValues.Instant(call.Value(0)!).UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        return ((ExactNumber)ticks).Divide(UnixUnit(call) == "milliseconds" ? TimeSpan.TicksPerMillisecond : TimeSpan.TicksPerSecond);
    }

    private static object FromUnix(OperatorCall call)
    {
        var perUnit = UnixUnit(call) == "milliseconds" ? TimeSpan.TicksPerMillisecond : TimeSpan.TicksPerSecond;
        var ticks = (call.Number(0) * perUnit).Round(0, NumberRounding.HalfAwayFromZero);
        if (!ticks.TryGetInteger(out var whole) || whole < DateTimeOffset.MinValue.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks ||
            whole > DateTimeOffset.MaxValue.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks)
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"{call.Number(0)} is outside the years 1 to 9999.");
        return DateTimeOffset.UnixEpoch.AddTicks((long)whole);
    }

    private static string UnixUnit(OperatorCall call)
    {
        var unit = call.Count > 1 ? call.Text(1) : "seconds";
        return unit is "seconds" or "milliseconds"
            ? unit
            : throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{unit}' is not seconds or milliseconds.");
    }

    private static object ParseDate(OperatorCall call)
    {
        var (text, format) = (call.Text(0), call.Text(1));
        var hasTime = format.Any(letter => letter is 'H' or 'h' or 'm' or 's' or 'f' or 'F' or 't' or 'z' or 'K');
        try
        {
            if (!hasTime)
            {
                return DateOnly.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date
                    : throw call.Error(ExpressionErrorCode.InvalidArgument, $"\"{text}\" is not a date in the format \"{format}\".");
            }
            return DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dateTime)
                ? dateTime
                : throw call.Error(ExpressionErrorCode.InvalidArgument, $"\"{text}\" is not a date-time in the format \"{format}\".");
        }
        catch (FormatException)
        {
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"\"{format}\" is not a date format.");
        }
    }
}
