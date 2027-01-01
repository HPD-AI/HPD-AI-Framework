using Text;
using Xunit;

public class CalculatorTests
{
    [Theory]
    [InlineData("2 * (3 + 4)", 14)]
    [InlineData("1 + 2 * 3", 7)]
    [InlineData("10 - 2 - 3", 5)]
    public void Evaluates(string text, double value) => Assert.Equal(value, Calculator.Evaluate(text));
}
