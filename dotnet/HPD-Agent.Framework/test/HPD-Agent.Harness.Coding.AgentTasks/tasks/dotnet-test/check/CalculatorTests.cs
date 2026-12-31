using Text;
using Xunit;

public class CalculatorTests
{
    [Theory]
    [InlineData("2 * (3 + 4)", 14)]
    [InlineData("1 + 2 * 3", 7)]
    [InlineData("10 - 2 - 3", 5)]
    [InlineData("10 - 2 + 3", 11)]
    [InlineData("24 / 4 / 2", 3)]
    [InlineData("24 / 4 * 2", 12)]
    [InlineData("-2 + 5", 3)]
    [InlineData("-2 * 3 + 10", 4)]
    [InlineData("-(2 + 3) - 1", -6)]
    [InlineData("3 - -2", 5)]
    [InlineData("1.5 * 4", 6)]
    public void Evaluates(string text, double value) => Assert.Equal(value, Calculator.Evaluate(text));

    [Theory]
    [InlineData("(1 + 2")]
    [InlineData("1 2")]
    [InlineData("1 +")]
    public void Refuses(string text) => Assert.Throws<FormatException>(() => Calculator.Evaluate(text));
}
