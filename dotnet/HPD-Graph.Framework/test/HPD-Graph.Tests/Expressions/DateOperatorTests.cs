using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;

namespace HPD.Graph.Tests.Expressions;

/// <summary>Dates, date-times and durations: month ends, leap years, DST changes in a named zone, and now.</summary>
public class DateOperatorTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 13, 9, 30, 0, TimeSpan.Zero);

    private static readonly Dictionary<string, object> Data = new()
    {
        ["created"] = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero),
        ["due"] = new DateOnly(2026, 12, 20),
        ["took"] = TimeSpan.FromMinutes(90)
    };

    private static object? Eval(string json) =>
        ExpressionEvaluator.Evaluate(ExpressionJson.Parse(json), new ExpressionScope { Outputs = Data, Now = Started });

    // The canonical text of a value: ISO 8601 for dates, date-times and durations.
    private static string Text(string json) =>
        (string)ExpressionEvaluator.Evaluate(ExpressionJson.Parse($$"""{"toText": {{json}}}"""),
            new ExpressionScope { Outputs = Data, Now = Started })!;

    private static ExpressionErrorCode Fails(string json)
    {
        var act = () => Eval(json);
        return act.Should().Throw<ExpressionException>().Which.Code;
    }

    [Theory]
    [InlineData("""{"date": "2026-12-13"}""", "2026-12-13")]
    [InlineData("""{"dateTime": "2026-12-13T09:00:00Z"}""", "2026-12-13T09:00:00Z")]
    [InlineData("""{"dateTime": "2026-12-13T09:00:00.5+01:00"}""", "2026-12-13T09:00:00.5+01:00")]
    [InlineData("""{"dateTime": "2026-12-13T09:00"}""", "2026-12-13T09:00:00Z")]
    [InlineData("""{"dateTime": {"date": "2026-12-13"}}""", "2026-12-13T00:00:00Z")]
    [InlineData("""{"date": {"dateTime": "2026-12-13T23:30:00-05:00"}}""", "2026-12-13")]
    [InlineData("""{"duration": "P7D"}""", "P7D")]
    [InlineData("""{"duration": "PT30M"}""", "PT30M")]
    [InlineData("""{"duration": "P1Y2M10DT2H30M"}""", "P1Y2M10DT2H30M")]
    [InlineData("""{"duration": "P2W"}""", "P14D")]
    [InlineData("""{"duration": "PT1.5S"}""", "PT1.5S")]
    [InlineData("""{"duration": "-P1D"}""", "-P1D")]
    [InlineData("\"${took}\"", "PT1H30M")]
    public void IsoTextIsReadAndWrittenCanonically(string json, string expected) =>
        Text(json).Should().Be(expected);

    [Theory]
    [InlineData("""{"date": "2026-13-01"}""")]
    [InlineData("""{"date": "13/12/2026"}""")]
    [InlineData("""{"dateTime": "yesterday"}""")]
    [InlineData("""{"duration": "7 days"}""")]
    [InlineData("""{"duration": "P1H"}""")]
    [InlineData("""{"duration": "PT1M1H"}""")]
    [InlineData("""{"inZone": [{"now": []}, "Mars/Olympus_Mons"]}""")]
    public void MalformedIsoValuesAreInvalid(string json) =>
        Fails(json).Should().Be(ExpressionErrorCode.InvalidArgument);

    [Theory]
    // Month ends clamp.
    [InlineData("""{"dateAdd": [{"dateTime": "2026-01-31T10:00:00Z"}, "P1M"]}""", "2026-02-28T10:00:00Z")]
    [InlineData("""{"dateAdd": [{"date": "2026-03-31"}, "P1M"]}""", "2026-04-30")]
    [InlineData("""{"dateSub": [{"date": "2026-03-31"}, "P1M"]}""", "2026-02-28")]
    // Leap years.
    [InlineData("""{"dateAdd": [{"date": "2028-01-31"}, "P1M"]}""", "2028-02-29")]
    [InlineData("""{"dateAdd": [{"date": "2028-02-29"}, "P1Y"]}""", "2029-02-28")]
    [InlineData("""{"dateAdd": [{"date": "2028-02-28"}, "P1D"]}""", "2028-02-29")]
    [InlineData("""{"dateAdd": [{"date": "2027-02-28"}, "P1D"]}""", "2027-03-01")]
    [InlineData("""{"dateAdd": [{"date": "2028-12-31"}, "P1D"]}""", "2029-01-01")]
    [InlineData("""{"add": [{"dateTime": "2026-12-31T23:00:00Z"}, {"duration": "PT2H"}]}""", "2027-01-01T01:00:00Z")]
    [InlineData("""{"sub": [{"dateTime": "2026-12-13T00:00:00Z"}, {"duration": "P7D"}]}""", "2026-12-06T00:00:00Z")]
    [InlineData("""{"add": [{"duration": "P1D"}, {"duration": "PT12H"}]}""", "P1DT12H")]
    [InlineData("""{"sub": [{"date": "2028-03-01"}, {"date": "2028-02-01"}]}""", "P29D")]
    [InlineData("""{"sub": [{"dateTime": "2026-12-13T10:00:00Z"}, {"dateTime": "2026-12-13T08:30:00Z"}]}""", "PT1H30M")]
    [InlineData("""{"mul": [{"duration": "PT1H30M"}, 3]}""", "PT4H30M")]
    [InlineData("""{"div": [{"duration": "PT1H"}, 4]}""", "PT15M")]
    public void CalendarArithmetic(string json, string expected) =>
        Text(json).Should().Be(expected);

    [Fact]
    public void ADurationDividedByADurationIsANumber() =>
        Eval("""{"div": [{"duration": "PT1H30M"}, {"duration": "PT30M"}]}""").Should().Be((ExactNumber)3);

    // America/New_York moves to EDT (-04:00) at 02:00 on 2026-03-08, and back to EST (-05:00) at 02:00 on 2026-11-01.
    [Theory]
    [InlineData("""{"inZone": [{"dateTime": "2026-03-07T14:00:00Z"}, "America/New_York"]}""",
        "2026-03-07T09:00:00-05:00[America/New_York]")]
    [InlineData("""{"dateAdd": [{"inZone": [{"dateTime": "2026-03-07T14:00:00Z"}, "America/New_York"]}, "P1D"]}""",
        "2026-03-08T09:00:00-04:00[America/New_York]")]
    [InlineData("""{"dateAdd": [{"inZone": [{"dateTime": "2026-03-07T14:00:00Z"}, "America/New_York"]}, "PT24H"]}""",
        "2026-03-08T10:00:00-04:00[America/New_York]")]
    [InlineData("""{"dateAdd": [{"inZone": [{"dateTime": "2026-10-31T13:00:00Z"}, "America/New_York"]}, "P1D"]}""",
        "2026-11-01T09:00:00-05:00[America/New_York]")]
    [InlineData("""{"dateAdd": [{"inZone": [{"dateTime": "2026-03-08T06:30:00Z"}, "America/New_York"]}, "P1D"]}""",
        "2026-03-09T01:30:00-04:00[America/New_York]")]
    [InlineData("""{"startOf": [{"dateTime": "2026-03-08T15:00:00Z"}, "day", "America/New_York"]}""",
        "2026-03-08T00:00:00-05:00[America/New_York]")]
    [InlineData("""{"endOf": [{"dateTime": "2026-03-08T15:00:00Z"}, "day", "America/New_York"]}""",
        "2026-03-08T23:59:59.9999999-04:00[America/New_York]")]
    [InlineData("""{"dateAdd": [{"inZone": [{"dateTime": "2026-02-07T07:30:00Z"}, "America/New_York"]}, "P1M"]}""",
        "2026-03-07T02:30:00-05:00[America/New_York]")]
    public void ZonedArithmeticFollowsTheWallClockAcrossDstChanges(string json, string expected) =>
        Text(json).Should().Be(expected);

    [Fact]
    public void ATimeInADstGapMovesForward() =>
        // 2026-03-07 02:30 plus one day is 02:30 on 2026-03-08, which does not exist; it becomes 03:30 EDT.
        Text("""{"dateAdd": [{"inZone": [{"dateTime": "2026-03-07T07:30:00Z"}, "America/New_York"]}, "P1D"]}""")
            .Should().Be("2026-03-08T03:30:00-04:00[America/New_York]");

    [Theory]
    // Consistent with dateAdd, whose January 31 plus a month is February 28.
    [InlineData("""{"dateDiff": [{"date": "2026-01-31"}, {"date": "2026-02-28"}, "months"]}""", "1")]
    [InlineData("""{"dateDiff": [{"date": "2026-01-31"}, {"date": "2026-02-27"}, "months"]}""", "0")]
    [InlineData("""{"dateDiff": [{"date": "2026-01-31"}, {"date": "2026-03-01"}, "months"]}""", "1")]
    [InlineData("""{"dateDiff": [{"date": "2024-02-29"}, {"date": "2028-02-28"}, "years"]}""", "3")]
    [InlineData("""{"dateDiff": [{"date": "2024-02-29"}, {"date": "2028-02-29"}, "years"]}""", "4")]
    [InlineData("""{"dateDiff": [{"date": "2026-12-20"}, {"date": "2026-12-13"}, "days"]}""", "-7")]
    [InlineData("""{"dateDiff": [{"date": "2026-01-01"}, {"date": "2026-12-31"}, "quarters"]}""", "3")]
    [InlineData("""{"dateDiff": ["${created}", {"now": []}, "days"]}""", "12")]
    [InlineData("""{"dateDiff": ["${created}", {"now": []}, "hours"]}""", "289")]
    [InlineData("""{"dateDiff": [{"dateTime": "2026-12-13T00:00:00Z"}, {"dateTime": "2026-12-13T00:00:01.999Z"}, "milliseconds"]}""", "1999")]
    [InlineData("""{"dateDiff": [{"inZone": [{"dateTime": "2026-03-07T14:00:00Z"}, "America/New_York"]}, {"inZone": [{"dateTime": "2026-03-08T13:00:00Z"}, "America/New_York"]}, "days"]}""", "1")]
    [InlineData("""{"dateDiff": [{"inZone": [{"dateTime": "2026-03-07T14:00:00Z"}, "America/New_York"]}, {"inZone": [{"dateTime": "2026-03-08T13:00:00Z"}, "America/New_York"]}, "hours"]}""", "23")]
    public void DateDiffCountsWholeUnits(string json, string expected) =>
        Eval(json)!.ToString().Should().Be(expected);

    [Theory]
    [InlineData("year", "2026")]
    [InlineData("quarter", "4")]
    [InlineData("month", "12")]
    [InlineData("day", "13")]
    [InlineData("hour", "9")]
    [InlineData("minute", "30")]
    [InlineData("weekday", "7")]
    [InlineData("dayOfYear", "347")]
    [InlineData("isoWeek", "50")]
    public void DatePartsOfNow(string part, string expected) =>
        Eval($$"""{"datePart": [{"now": []}, "{{part}}"]}""")!.ToString().Should().Be(expected);

    [Fact]
    public void DatePartsInAZone()
    {
        Eval("""{"datePart": [{"now": []}, "hour", "Asia/Tokyo"]}""")!.ToString().Should().Be("18");
        Eval("""{"datePart": [{"dateTime": "2026-12-31T23:00:00Z"}, "year", "Asia/Tokyo"]}""")!.ToString().Should().Be("2027");
        Fails("""{"datePart": [{"date": "2026-12-13"}, "hour"]}""").Should().Be(ExpressionErrorCode.InvalidArgument);
    }

    [Theory]
    [InlineData("""{"startOf": [{"now": []}, "week"]}""", "2026-12-07T00:00:00Z")]
    [InlineData("""{"startOf": [{"now": []}, "month"]}""", "2026-12-01T00:00:00Z")]
    [InlineData("""{"startOf": [{"now": []}, "quarter"]}""", "2026-10-01T00:00:00Z")]
    [InlineData("""{"startOf": [{"now": []}, "year"]}""", "2026-01-01T00:00:00Z")]
    [InlineData("""{"endOf": [{"date": "2028-02-10"}, "month"]}""", "2028-02-29")]
    [InlineData("""{"endOf": [{"date": "2026-12-13"}, "week"]}""", "2026-12-13")]
    [InlineData("""{"startOf": ["${due}", "week"]}""", "2026-12-14")]
    [InlineData("""{"today": []}""", "2026-12-13")]
    [InlineData("""{"today": "Pacific/Kiritimati"}""", "2026-12-13")]
    [InlineData("""{"today": "Asia/Tokyo"}""", "2026-12-13")]
    [InlineData("""{"fromUnix": 0}""", "1970-01-01T00:00:00Z")]
    [InlineData("""{"fromUnix": [1765618200500, "milliseconds"]}""", "2025-12-13T09:30:00.5Z")]
    [InlineData("""{"parseDate": ["13/12/2026", "dd/MM/yyyy"]}""", "2026-12-13")]
    [InlineData("""{"parseDate": ["13/12/2026 09:05", "dd/MM/yyyy HH:mm"]}""", "2026-12-13T09:05:00Z")]
    public void BoundariesUnixAndParsing(string json, string expected) =>
        Text(json).Should().Be(expected);

    [Fact]
    public void UnixTimeIsExact()
    {
        Eval("""{"toUnix": {"dateTime": "1970-01-01T00:00:01.5Z"}}""").Should().Be(ExactNumber.Parse("1.5"));
        Eval("""{"toUnix": [{"dateTime": "1970-01-01T00:00:01.5Z"}, "milliseconds"]}""").Should().Be((ExactNumber)1500);
    }

    [Fact]
    public void DatesCompareAndConditionsReadThem()
    {
        ((bool)Eval("""{"lt": ["${created}", {"dateSub": [{"now": []}, "P7D"]}]}""")!).Should().BeTrue();
        ((bool)Eval("""{"gt": ["${due}", {"today": []}]}""")!).Should().BeTrue();
        ((bool)Eval("""{"equals": [{"inZone": [{"now": []}, "Asia/Tokyo"]}, {"now": []}]}""")!).Should().BeTrue("the same instant");
        ((bool)Eval("""{"lt": ["${took}", {"duration": "PT2H"}]}""")!).Should().BeTrue();
        ((bool)Eval("""{"equals": [{"duration": "P1D"}, {"duration": "PT24H"}]}""")!).Should().BeTrue();
        Fails("""{"lt": [{"duration": "P1M"}, {"duration": "P30D"}]}""").Should().Be(ExpressionErrorCode.InvalidArgument);
        Fails("""{"lt": ["${due}", "${created}"]}""").Should().Be(ExpressionErrorCode.TypeMismatch);
        Fails("""{"dateAdd": ["${due}", "PT1H"]}""").Should().Be(ExpressionErrorCode.InvalidArgument);
        Fails("""{"mul": [{"duration": "P1M"}, 1.5]}""").Should().Be(ExpressionErrorCode.InvalidArgument);
    }

    [Fact]
    public void NowNeedsARunningExecution()
    {
        var act = () => ExpressionEvaluator.Evaluate(ExpressionJson.Parse("""{"now": []}"""), new ExpressionScope());

        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.InvalidArgument);
        Eval("""{"now": []}""").Should().Be(Started);
    }
}
