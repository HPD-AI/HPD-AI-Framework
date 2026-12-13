using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;
using static HPD.Graph.Tests.Expressions.ExpressionOperatorTests;

namespace HPD.Graph.Tests.Expressions;

/// <summary>Powers, logarithms, trigonometry, bit operations and integer functions.</summary>
public class MathOperatorTests
{
    private static string Of(string json) => Eval(json)!.ToString()!;

    private static double Approx(string json) => ((ExactNumber)Eval(json)!).ToDouble();

    // From the proposal's observed edge cases.
    [Theory]
    [InlineData("""{"sqrt": -1}""")]
    [InlineData("""{"pow": [-8, {"div": [1, 3]}]}""")]
    public void RootsOfNegativeNumbersAreInvalid(string json) =>
        Fails(json).Code.Should().Be(ExpressionErrorCode.InvalidArgument);

    [Theory]
    [InlineData("""{"pow": [2, 10]}""", "1024")]
    [InlineData("""{"pow": [2, 100]}""", "1267650600228229401496703205376")]
    [InlineData("""{"pow": [1.5, 2]}""", "2.25")]
    [InlineData("""{"pow": [-2, 3]}""", "-8")]
    [InlineData("""{"pow": [2, -2]}""", "0.25")]
    [InlineData("""{"pow": [10, 0]}""", "1")]
    [InlineData("""{"pow": [0, 0]}""", "1")]
    [InlineData("""{"pow": [-1, 1000001]}""", "-1")]
    [InlineData("""{"sqrt": 16}""", "4")]
    [InlineData("""{"sqrt": 0.0004}""", "0.02")]
    [InlineData("""{"sqrt": 2.25}""", "1.5")]
    [InlineData("""{"sqrt": 152415787532388367504942236884722755800955129}""", "12345678901234567890123")]
    [InlineData("""{"cbrt": -27}""", "-3")]
    [InlineData("""{"cbrt": 0.001}""", "0.1")]
    [InlineData("""{"log10": 1000}""", "3")]
    [InlineData("""{"log2": 1024}""", "10")]
    [InlineData("""{"hypot": [3, 4]}""", "5")]
    [InlineData("""{"sin": 0}""", "0")]
    [InlineData("""{"cos": 0}""", "1")]
    public void ExactWhereTheValueIsExact(string json, string expected) =>
        Of(json).Should().Be(expected);

    [Theory]
    [InlineData("""{"pow": [2, 0.5]}""", 1.4142135623730951)]
    [InlineData("""{"sqrt": 2}""", 1.4142135623730951)]
    [InlineData("""{"cbrt": 2}""", 1.2599210498948732)]
    [InlineData("""{"exp": 1}""", Math.E)]
    [InlineData("""{"ln": {"e": []}}""", 1.0)]
    [InlineData("""{"log": [8, 2]}""", 3.0)]
    [InlineData("""{"sin": {"div": [{"pi": []}, 2]}}""", 1.0)]
    [InlineData("""{"atan2": [1, 1]}""", Math.PI / 4)]
    [InlineData("""{"degrees": {"pi": []}}""", 180.0)]
    [InlineData("""{"radians": 180}""", Math.PI)]
    [InlineData("""{"asin": 1}""", Math.PI / 2)]
    [InlineData("""{"acos": -1}""", Math.PI)]
    [InlineData("""{"tanh": 100}""", 1.0)]
    [InlineData("""{"pi": []}""", Math.PI)]
    public void ApproximateOperatorsReturnFiniteDecimals(string json, double expected) =>
        Approx(json).Should().BeApproximately(expected, 1e-12);

    [Fact]
    public void ApproximateOperatorsAreMarked()
    {
        foreach (var name in new[] { "sqrt", "cbrt", "pow", "exp", "ln", "log", "sin", "atan2", "pi", "e", "stddev" })
            ExpressionOperators.Descriptor(name)!.Approximate.Should().BeTrue(name);
        foreach (var name in new[] { "add", "div", "mod", "round", "gcd", "bitAnd", "sum" })
            ExpressionOperators.Descriptor(name)!.Approximate.Should().BeFalse(name);
    }

    [Theory]
    [InlineData("""{"ln": 0}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"log10": -1}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"log": [8, 1]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"asin": 1.5}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"pow": [0, -1]}""", ExpressionErrorCode.DivisionByZero)]
    [InlineData("""{"pow": [10, 309]}""", ExpressionErrorCode.NumberOutOfRange)]
    [InlineData("""{"pow": [2, 1.5e10]}""", ExpressionErrorCode.NumberOutOfRange)]
    [InlineData("""{"exp": 1000}""", ExpressionErrorCode.NumberOutOfRange)]
    [InlineData("""{"cosh": 1000}""", ExpressionErrorCode.NumberOutOfRange)]
    [InlineData("""{"pow": [1.000001, 300]}""", ExpressionErrorCode.LimitExceeded)]
    [InlineData("""{"factorial": 171}""", ExpressionErrorCode.NumberOutOfRange)]
    [InlineData("""{"factorial": -1}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"bitAnd": [1.5, 1]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"isEven": 2.5}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"shiftLeft": [1, -1]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"shiftLeft": [1, 1100]}""", ExpressionErrorCode.NumberOutOfRange)]
    public void MathReportsItsDomain(string json, ExpressionErrorCode code) =>
        Fails(json).Code.Should().Be(code);

    [Theory]
    [InlineData("""{"bitAnd": [12, 10]}""", "8")]
    [InlineData("""{"bitOr": [12, 10, 1]}""", "15")]
    [InlineData("""{"bitXor": [12, 10]}""", "6")]
    [InlineData("""{"bitNot": 5}""", "-6")]
    [InlineData("""{"bitAnd": [-1, 255]}""", "255")]
    [InlineData("""{"shiftLeft": [1, 64]}""", "18446744073709551616")]
    [InlineData("""{"shiftRight": [-9, 1]}""", "-5")]
    [InlineData("""{"shiftRight": [256, 4]}""", "16")]
    [InlineData("""{"gcd": [12, 18, 27]}""", "3")]
    [InlineData("""{"gcd": [-12, 18]}""", "6")]
    [InlineData("""{"lcm": [4, 6]}""", "12")]
    [InlineData("""{"lcm": [0, 6]}""", "0")]
    [InlineData("""{"factorial": 0}""", "1")]
    [InlineData("""{"factorial": 20}""", "2432902008176640000")]
    [InlineData("""{"factorial": 25}""", "15511210043330985984000000")]
    [InlineData("""{"isEven": -4}""", "True")]
    [InlineData("""{"isOdd": 7}""", "True")]
    [InlineData("""{"isOdd": 0}""", "False")]
    public void IntegerOperatorsAreExact(string json, string expected) =>
        Of(json).Should().Be(expected);
}
