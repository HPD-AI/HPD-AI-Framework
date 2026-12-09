using System.Globalization;
using HPD.Agent;

namespace StudioPreview;

/// <summary>
/// Simple arithmetic for trying tool calls in Studio. Each operation is its own tool, so one question usually takes
/// several calls in a row.
/// </summary>
public sealed class MathTools
{
    [AIFunction(Name = "add")]
    [AIDescription("Adds two numbers.")]
    public double Add([AIDescription("The first number.")] double a, [AIDescription("The second number.")] double b) => a + b;

    [AIFunction(Name = "subtract")]
    [AIDescription("Subtracts b from a.")]
    public double Subtract([AIDescription("The number to subtract from.")] double a, [AIDescription("The number to subtract.")] double b) => a - b;

    [AIFunction(Name = "multiply")]
    [AIDescription("Multiplies two numbers.")]
    public double Multiply([AIDescription("The first number.")] double a, [AIDescription("The second number.")] double b) => a * b;

    [AIFunction(Name = "divide")]
    [AIDescription("Divides a by b. Fails when b is zero.")]
    public double Divide([AIDescription("The dividend.")] double a, [AIDescription("The divisor.")] double b)
        => b == 0 ? throw new ArgumentException("Cannot divide by zero.", nameof(b)) : a / b;

    [AIFunction(Name = "power")]
    [AIDescription("Raises a number to a power.")]
    public double Power([AIDescription("The base.")] double value, [AIDescription("The exponent.")] double exponent)
        => Math.Pow(value, exponent);

    [AIFunction(Name = "square_root")]
    [AIDescription("The square root of a non-negative number.")]
    public double SquareRoot([AIDescription("A number zero or greater.")] double value)
        => value < 0 ? throw new ArgumentException("Cannot take the square root of a negative number.", nameof(value)) : Math.Sqrt(value);

    [AIFunction(Name = "factorial")]
    [AIDescription("n! for a whole number n from 0 to 170.")]
    public string Factorial([AIDescription("A whole number from 0 to 170.")] int n)
    {
        if (n is < 0 or > 170) throw new ArgumentOutOfRangeException(nameof(n), "n must be from 0 to 170.");
        double result = 1;
        for (int i = 2; i <= n; i++) result *= i;
        return result.ToString("R", CultureInfo.InvariantCulture);
    }
}
