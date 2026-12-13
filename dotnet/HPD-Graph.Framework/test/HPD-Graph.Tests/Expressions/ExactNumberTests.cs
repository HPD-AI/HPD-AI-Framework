using System.Numerics;
using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;

namespace HPD.Graph.Tests.Expressions;

public class ExactNumberTests
{
    private static ExactNumber N(string text) => ExactNumber.Parse(text);

    [Fact]
    public void DecimalsAddExactly() =>
        (N("0.1") + N("0.2")).Should().Be(N("0.3"));

    [Fact]
    public void IntegersBeyondDoubleStayExact()
    {
        (N("9007199254740993") + N("0")).ToString().Should().Be("9007199254740993");
        (N("9007199254740992") + N("1")).ToString().Should().Be("9007199254740993");
    }

    [Fact]
    public void IntegersNeverWrap()
    {
        ((ExactNumber)long.MaxValue + 1).ToString().Should().Be("9223372036854775808");
        ((ExactNumber)long.MinValue - 1).ToString().Should().Be("-9223372036854775809");
        (ExactNumber.From(ulong.MaxValue) * 2).ToString().Should().Be("36893488147419103230");
    }

    [Theory]
    [InlineData("1", "8", "0.125")]
    [InlineData("10", "4", "2.5")]
    [InlineData("-7", "2", "-3.5")]
    [InlineData("1", "3", "0.3333333333333333333333333333333333")]
    [InlineData("2", "3", "0.6666666666666666666666666666666667")]
    [InlineData("-2", "3", "-0.6666666666666666666666666666666667")]
    [InlineData("100", "7", "14.28571428571428571428571428571429")]
    [InlineData("1e40", "3", "3333333333333333333333333333333333000000")]
    [InlineData("0.000001", "7", "0.0000001428571428571428571428571428571429")]
    public void DivisionIsExactWhenItTerminatesAndOtherwiseHas34Digits(string dividend, string divisor, string quotient) =>
        N(dividend).Divide(N(divisor)).ToString().Should().Be(quotient);

    [Fact]
    public void ATerminatingQuotientKeepsEveryDigit()
    {
        var quotient = ExactNumber.One.Divide(BigInteger.Pow(2, 100));

        quotient.Scale.Should().Be(100);
        (quotient * BigInteger.Pow(2, 100)).Should().Be(ExactNumber.One);
    }

    [Theory]
    [InlineData("2", "3", 1, "0.7")]
    [InlineData("1", "6", 2, "0.17")]
    [InlineData("-1", "6", 2, "-0.17")]
    [InlineData("5", "11", 3, "0.455")]
    public void RoundingOfAQuotientIsToTheNearest(string dividend, string divisor, int digits, string quotient) =>
        N(dividend).Divide(N(divisor), digits).ToString().Should().Be(quotient);

    [Fact]
    public void DivisionByZeroThrows()
    {
        var act = () => ExactNumber.One.Divide(ExactNumber.Zero);

        act.Should().Throw<DivideByZeroException>();
    }

    [Theory]
    [InlineData("1e-300", "2e-300", -1)]
    [InlineData("1e400", "2e400", -1)]
    [InlineData("9.99999999999999999999999999999999", "10", -1)]
    [InlineData("-10.01", "-10", -1)]
    [InlineData("100.00", "1e2", 0)]
    [InlineData("-0e400", "0", 0)]
    [InlineData("1e400", "1", 1)]
    [InlineData("-1e400", "1e-400", -1)]
    public void NumbersCompareByValue(string left, string right, int order) =>
        Math.Sign(N(left).CompareTo(N(right))).Should().Be(order);

    [Theory]
    [InlineData("1000", "1000")]
    [InlineData("1e3", "1000")]
    [InlineData("1.50", "1.5")]
    [InlineData("-0.001", "-0.001")]
    [InlineData("-0", "0")]
    [InlineData("12.5e-3", "0.0125")]
    public void TextIsPlainDecimal(string text, string written) =>
        N(text).ToString().Should().Be(written);

    [Theory]
    [InlineData("01")]
    [InlineData("+1")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("0x10")]
    [InlineData("Infinity")]
    [InlineData("NaN")]
    [InlineData("1e")]
    [InlineData("1 ")]
    [InlineData("")]
    public void ParsingIsStrictJson(string text) =>
        ExactNumber.TryParse(text, out _).Should().BeFalse();

    [Fact]
    public void DoublesConvertByTheirShortestDigits()
    {
        ExactNumber.From(0.1).Should().Be(N("0.1"));
        ExactNumber.From(1e300).Should().Be(N("1e300"));
        ExactNumber.From(0.1f).Should().Be(N("0.1"));
        ExactNumber.From(1.10m).Should().Be(N("1.1"));
        N("0.1").ToDouble().Should().Be(0.1);
    }

    [Fact]
    public void ThereIsNoInfinityOrNaN()
    {
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var act = () => ExactNumber.From(value);
            act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.NumberOutOfRange);
        }
    }

    [Fact]
    public void RangeIsTheLargestFiniteDouble()
    {
        ExactNumber.From(double.MaxValue).IsInRange.Should().BeTrue();
        N("-1.7976931348623157e308").IsInRange.Should().BeTrue();
        N("1.7976931348623158e308").IsInRange.Should().BeFalse();
        N("1e309").IsInRange.Should().BeFalse();
        (N("1e308") * 10).IsInRange.Should().BeFalse("1e308 * 10 is number_out_of_range");
        N("1e-400").IsInRange.Should().BeTrue("only the magnitude is capped");
        N("9007199254740993").IsInRange.Should().BeTrue();
    }

    [Fact]
    public void SignificantDigitsAreCounted()
    {
        N("0." + new string('1', 1000)).SignificantDigits.Should().Be(1000);
        N("1e300").SignificantDigits.Should().Be(1);
        N("-120.50").SignificantDigits.Should().Be(4);
        ExactNumber.Zero.SignificantDigits.Should().Be(1);
    }

    // value, then floor, ceiling, down (truncate), up, halfAwayFromZero, halfEven, halfUp, halfDown
    [Theory]
    [InlineData("2.5", 2, 3, 2, 3, 3, 2, 3, 2)]
    [InlineData("-2.5", -3, -2, -2, -3, -3, -2, -2, -3)]
    [InlineData("3.5", 3, 4, 3, 4, 4, 4, 4, 3)]
    [InlineData("-3.5", -4, -3, -3, -4, -4, -4, -3, -4)]
    [InlineData("2.4", 2, 3, 2, 3, 2, 2, 2, 2)]
    [InlineData("-2.6", -3, -2, -2, -3, -3, -3, -3, -3)]
    [InlineData("2", 2, 2, 2, 2, 2, 2, 2, 2)]
    [InlineData("-0.5", -1, 0, 0, -1, -1, 0, 0, -1)]
    public void EveryRoundingModeMatchesTheTable(
        string value, int floor, int ceiling, int down, int up, int halfAway, int halfEven, int halfUp, int halfDown)
    {
        var number = N(value);
        number.Round(0, NumberRounding.Floor).Should().Be((ExactNumber)floor);
        number.Round(0, NumberRounding.Ceiling).Should().Be((ExactNumber)ceiling);
        number.Round(0, NumberRounding.Down).Should().Be((ExactNumber)down);
        number.Round(0, NumberRounding.Up).Should().Be((ExactNumber)up);
        number.Round(0, NumberRounding.HalfAwayFromZero).Should().Be((ExactNumber)halfAway);
        number.Round(0, NumberRounding.HalfEven).Should().Be((ExactNumber)halfEven);
        number.Round(0, NumberRounding.HalfUp).Should().Be((ExactNumber)halfUp);
        number.Round(0, NumberRounding.HalfDown).Should().Be((ExactNumber)halfDown);
    }

    [Theory]
    [InlineData("1.255", 2, "1.26")]
    [InlineData("1.245", 2, "1.25")]
    [InlineData("1234.5", -2, "1200")]
    [InlineData("1250", -2, "1300")]
    [InlineData("0.1", 5, "0.1")]
    public void RoundingKeepsDecimalPlaces(string value, int digits, string rounded) =>
        N(value).Round(digits, NumberRounding.HalfAwayFromZero).Should().Be(N(rounded));

    // dividend, divisor, intDiv (floored), mod (sign of divisor), rem (sign of dividend)
    [Theory]
    [InlineData("7", "3", "2", "1", "1")]
    [InlineData("-7", "3", "-3", "2", "-1")]
    [InlineData("7", "-3", "-3", "-2", "1")]
    [InlineData("-7", "-3", "2", "-1", "-1")]
    [InlineData("6", "3", "2", "0", "0")]
    [InlineData("-6", "3", "-2", "0", "0")]
    [InlineData("5.5", "2", "2", "1.5", "1.5")]
    [InlineData("-5.5", "2", "-3", "0.5", "-1.5")]
    [InlineData("0.3", "0.1", "3", "0", "0")]
    public void ModAndRemMatchTheTable(string dividend, string divisor, string intDiv, string mod, string rem)
    {
        N(dividend).FloorDivide(N(divisor)).Should().Be(N(intDiv));
        N(dividend).Modulo(N(divisor)).Should().Be(N(mod));
        N(dividend).Remainder(N(divisor)).Should().Be(N(rem));
    }

    [Fact]
    public void IntegersAreRecognised()
    {
        N("1e3").TryGetInt32(out var thousand).Should().BeTrue();
        thousand.Should().Be(1000);
        N("2.5").TryGetInt32(out _).Should().BeFalse();
        N("1e20").TryGetInt32(out _).Should().BeFalse();
        N("1e20").TryGetInteger(out var big).Should().BeTrue();
        big.Should().Be(BigInteger.Pow(10, 20));
    }
}
