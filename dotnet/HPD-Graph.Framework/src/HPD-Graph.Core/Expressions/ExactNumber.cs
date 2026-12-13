using System.Globalization;
using System.Numerics;
using System.Text;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Graph.Core.Expressions;

/// <summary>
/// An exact decimal number: <see cref="Unscaled"/> × 10^-<see cref="Scale"/>. Integers have any size and decimals
/// any number of digits, so addition, subtraction and multiplication are exact; division is exact when the quotient
/// terminates and is otherwise rounded half even to <see cref="DivisionDigits"/> significant digits. There is no
/// infinity and no NaN.
/// </summary>
public readonly struct ExactNumber : IEquatable<ExactNumber>, IComparable<ExactNumber>, IFormattable
{
    /// <summary>The significant digits of a quotient that does not terminate (IEEE 754 decimal128).</summary>
    public const int DivisionDigits = 34;

    private const double Log10Of2 = 0.30102999566398120;

    private ExactNumber(BigInteger unscaled, int scale)
    {
        Unscaled = unscaled;
        Scale = scale;
    }

    public static ExactNumber Zero => default;

    public static ExactNumber One => new(BigInteger.One, 0);

    /// <summary>The digits, with no trailing zero (zero is 0 with scale 0).</summary>
    public BigInteger Unscaled { get; }

    /// <summary>Digits after the decimal point; negative for trailing zeros of an integer.</summary>
    public int Scale { get; }

    public int Sign => Unscaled.Sign;

    public bool IsZero => Unscaled.IsZero;

    public bool IsInteger => Scale <= 0;

    /// <summary>The number <paramref name="unscaled"/> × 10^-<paramref name="scale"/>.</summary>
    public static ExactNumber Create(BigInteger unscaled, int scale)
    {
        if (unscaled.IsZero)
            return Zero;
        while (unscaled % 10 == 0)
        {
            // Strip trailing zeros in large steps first.
            var step = 1;
            while (step < 64 && unscaled % Pow10(step * 2) == 0)
                step *= 2;
            unscaled /= Pow10(step);
            scale = checked(scale - step);
        }
        return new ExactNumber(unscaled, scale);
    }

    public static implicit operator ExactNumber(int value) => Create(value, 0);

    public static implicit operator ExactNumber(long value) => Create(value, 0);

    public static implicit operator ExactNumber(BigInteger value) => Create(value, 0);

    public static ExactNumber From(ulong value) => Create(value, 0);

    public static ExactNumber From(decimal value) => FromParts(NumberParts.Read(value));

    /// <summary>The exact value of a finite double, written with its shortest round-trip digits.</summary>
    public static ExactNumber From(double value) =>
        double.IsFinite(value)
            ? FromParts(NumberParts.Read(value.ToString("R", CultureInfo.InvariantCulture)))
            : throw new ExpressionException(ExpressionErrorCode.NumberOutOfRange, $"{value} is not a finite number.");

    /// <inheritdoc cref="From(double)"/>
    public static ExactNumber From(float value) =>
        float.IsFinite(value)
            ? FromParts(NumberParts.Read(value.ToString("R", CultureInfo.InvariantCulture)))
            : throw new ExpressionException(ExpressionErrorCode.NumberOutOfRange, $"{value} is not a finite number.");

    /// <summary>Reads strict JSON number text: no leading +, no leading zeros, no hex, no Infinity or NaN.</summary>
    public static bool TryParse(string? text, out ExactNumber value)
    {
        value = Zero;
        if (string.IsNullOrEmpty(text) || !IsJsonNumber(text))
            return false;
        var parts = NumberParts.Read(text);
        if (!TryFromParts(parts, out value))
            return false;
        return true;
    }

    /// <summary>Reads strict JSON number text.</summary>
    public static ExactNumber Parse(string text) =>
        TryParse(text, out var value)
            ? value
            : throw new FormatException($"'{text}' is not a JSON number.");

    internal static ExactNumber FromParts(NumberParts parts) =>
        TryFromParts(parts, out var value)
            ? value
            : throw new ExpressionException(ExpressionErrorCode.NumberOutOfRange,
                parts.Kind == NumberKind.Finite ? "The number's exponent is too large." : "The number is not finite.");

    private static bool TryFromParts(NumberParts parts, out ExactNumber value)
    {
        value = Zero;
        if (parts.Kind != NumberKind.Finite)
            return false;
        if (parts.Sign == 0)
            return true;
        var scale = parts.Digits.Length - parts.Magnitude;
        if (scale > int.MaxValue / 4 || scale < int.MinValue / 4)
            return false;
        value = new ExactNumber(
            BigInteger.Parse(parts.Digits, NumberStyles.None, CultureInfo.InvariantCulture) * parts.Sign, (int)scale);
        return true;
    }

    /// <summary>The largest finite double, the largest magnitude a number may have.</summary>
    public static ExactNumber MaxMagnitude { get; } = From(double.MaxValue);

    /// <summary>
    /// Whether the magnitude is at most the largest finite double, so any JSON consumer reads the number back as a
    /// finite number.
    /// </summary>
    public bool IsInRange => IsZero || Abs().CompareTo(MaxMagnitude) <= 0;

    /// <summary>The number of significant digits (1 for zero).</summary>
    public int SignificantDigits => DigitCount(BigInteger.Abs(Unscaled));

    /// <summary>A short form for messages: the number, or its leading digits and exponent when it is long.</summary>
    public string Describe()
    {
        var digits = BigInteger.Abs(Unscaled).ToString(CultureInfo.InvariantCulture);
        if (digits.Length + Math.Abs(Scale) <= 40)
            return ToString();
        var exponent = (long)digits.Length - 1 - Scale;
        return $"{(Sign < 0 ? "-" : "")}{digits[0]}.{digits[1..Math.Min(digits.Length, 8)]}e{exponent} ({digits.Length} digits)";
    }

    public ExactNumber Negate() => new(-Unscaled, Scale);

    public ExactNumber Abs() => Sign < 0 ? Negate() : this;

    public ExactNumber Add(ExactNumber other)
    {
        if (IsZero)
            return other;
        if (other.IsZero)
            return this;
        var (left, right, scale) = Align(this, other);
        return Create(left + right, scale);
    }

    public ExactNumber Subtract(ExactNumber other) => Add(other.Negate());

    public ExactNumber Multiply(ExactNumber other) =>
        IsZero || other.IsZero ? Zero : Create(Unscaled * other.Unscaled, checked(Scale + other.Scale));

    /// <summary>
    /// The quotient: exact when it terminates, otherwise rounded half even to <paramref name="digits"/> significant
    /// digits.
    /// </summary>
    /// <exception cref="DivideByZeroException">The divisor is zero.</exception>
    public ExactNumber Divide(ExactNumber divisor, int digits = DivisionDigits)
    {
        if (divisor.IsZero)
            throw new DivideByZeroException();
        if (IsZero)
            return Zero;

        var sign = Sign * divisor.Sign;
        var dividend = BigInteger.Abs(Unscaled);
        var by = BigInteger.Abs(divisor.Unscaled);
        var scale = checked(Scale - divisor.Scale);

        // The quotient terminates when the reduced divisor has no prime factors but 2 and 5.
        var gcd = BigInteger.GreatestCommonDivisor(dividend, by);
        var reduced = by / gcd;
        var twos = 0;
        var fives = 0;
        while (reduced.IsEven)
        {
            reduced >>= 1;
            twos++;
        }
        while (reduced % 5 == 0)
        {
            reduced /= 5;
            fives++;
        }
        if (reduced.IsOne)
        {
            var places = Math.Max(twos, fives);
            return Create(sign * (dividend / gcd * Pow10(places) / (by / gcd)), checked(scale + places));
        }

        // Enough digits that the integer quotient has at least the digits wanted, then round the excess away.
        var shift = Math.Max(0, digits + DigitCount(by) - DigitCount(dividend) + 1);
        var quotient = BigInteger.DivRem(dividend * Pow10(shift), by, out var remainder);
        var excess = DigitCount(quotient) - digits;
        if (excess > 0)
        {
            var unit = Pow10(excess);
            var kept = BigInteger.DivRem(quotient, unit, out var dropped);
            // The part dropped is (dropped + remainder / by) / unit; compare twice it with one unit.
            var twice = (dropped * by + remainder) * 2;
            var half = unit * by;
            quotient = twice > half || (twice == half && !kept.IsEven) ? kept + 1 : kept;
            shift -= excess;
        }
        else
        {
            var twice = remainder * 2;
            if (twice > by || (twice == by && !quotient.IsEven))
                quotient += 1;
        }
        return Create(sign * quotient, checked(scale + shift));
    }

    /// <summary>The number rounded to <paramref name="digits"/> decimal places (negative: to tens, hundreds, ...).</summary>
    public ExactNumber Round(int digits, NumberRounding mode)
    {
        if (Scale <= digits)
            return this;
        var unit = Pow10(Scale - digits);
        var kept = BigInteger.DivRem(Unscaled, unit, out var dropped);   // truncated toward zero
        if (dropped.IsZero)
            return Create(kept, digits);
        var sign = Unscaled.Sign;
        var twice = BigInteger.Abs(dropped) * 2;
        var half = twice.CompareTo(unit);   // <0 below half, 0 exactly half, >0 above
        var awayFromZero = mode switch
        {
            NumberRounding.Up => true,
            NumberRounding.Down => false,
            NumberRounding.Ceiling => sign > 0,
            NumberRounding.Floor => sign < 0,
            NumberRounding.HalfAwayFromZero => half >= 0,
            NumberRounding.HalfEven => half > 0 || (half == 0 && !kept.IsEven),
            NumberRounding.HalfUp => half > 0 || (half == 0 && sign > 0),
            NumberRounding.HalfDown => half > 0 || (half == 0 && sign < 0),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
        };
        return Create(awayFromZero ? kept + sign : kept, digits);
    }

    /// <summary>The floored integer quotient: the largest integer at most this ÷ <paramref name="divisor"/>.</summary>
    /// <exception cref="DivideByZeroException">The divisor is zero.</exception>
    public ExactNumber FloorDivide(ExactNumber divisor)
    {
        if (divisor.IsZero)
            throw new DivideByZeroException();
        var (left, right, _) = Align(this, divisor);
        var quotient = BigInteger.DivRem(left, right, out var remainder);
        if (!remainder.IsZero && (remainder.Sign < 0) != (right.Sign < 0))
            quotient -= 1;
        return Create(quotient, 0);
    }

    /// <summary>The floored modulo, with the sign of the divisor: <c>mod(-7, 3) = 2</c>.</summary>
    public ExactNumber Modulo(ExactNumber divisor) => Subtract(divisor.Multiply(FloorDivide(divisor)));

    /// <summary>The truncated remainder, with the sign of the dividend: <c>rem(-7, 3) = -1</c>.</summary>
    public ExactNumber Remainder(ExactNumber divisor)
    {
        if (divisor.IsZero)
            throw new DivideByZeroException();
        var (left, right, scale) = Align(this, divisor);
        return Create(BigInteger.Remainder(left, right), scale);
    }

    public int CompareTo(ExactNumber other)
    {
        if (Sign != other.Sign)
            return Sign.CompareTo(other.Sign);
        if (Sign == 0)
            return 0;
        // The position of the leading digit decides first, so very different numbers are not aligned.
        var magnitude = (long)DigitCount(BigInteger.Abs(Unscaled)) - Scale;
        var otherMagnitude = (long)DigitCount(BigInteger.Abs(other.Unscaled)) - other.Scale;
        if (magnitude != otherMagnitude)
            return Sign * magnitude.CompareTo(otherMagnitude);
        var (left, right, _) = Align(this, other);
        return left.CompareTo(right);
    }

    public bool Equals(ExactNumber other) => Unscaled == other.Unscaled && Scale == other.Scale;

    public override bool Equals(object? obj) => obj is ExactNumber other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Unscaled, Scale);

    public static bool operator ==(ExactNumber left, ExactNumber right) => left.Equals(right);

    public static bool operator !=(ExactNumber left, ExactNumber right) => !left.Equals(right);

    public static bool operator <(ExactNumber left, ExactNumber right) => left.CompareTo(right) < 0;

    public static bool operator >(ExactNumber left, ExactNumber right) => left.CompareTo(right) > 0;

    public static bool operator <=(ExactNumber left, ExactNumber right) => left.CompareTo(right) <= 0;

    public static bool operator >=(ExactNumber left, ExactNumber right) => left.CompareTo(right) >= 0;

    public static ExactNumber operator +(ExactNumber left, ExactNumber right) => left.Add(right);

    public static ExactNumber operator -(ExactNumber left, ExactNumber right) => left.Subtract(right);

    public static ExactNumber operator *(ExactNumber left, ExactNumber right) => left.Multiply(right);

    public static ExactNumber operator -(ExactNumber value) => value.Negate();

    /// <summary>The integer value, when the number is one.</summary>
    public bool TryGetInteger(out BigInteger value)
    {
        value = IsInteger ? Unscaled * Pow10(-Scale) : BigInteger.Zero;
        return IsInteger;
    }

    /// <summary>The value as an <see cref="int"/>, when it is an integer in range.</summary>
    public bool TryGetInt32(out int value)
    {
        value = 0;
        if (!IsInteger || Scale < -10 || !TryGetInteger(out var integer) || integer < int.MinValue || integer > int.MaxValue)
            return false;
        value = (int)integer;
        return true;
    }

    /// <summary>The nearest double, for approximate operators.</summary>
    public double ToDouble() =>
        double.Parse(
            $"{Unscaled.ToString(CultureInfo.InvariantCulture)}E{(-(long)Scale).ToString(CultureInfo.InvariantCulture)}",
            NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>Plain decimal text, without an exponent: <c>1000</c>, <c>0.001</c>, <c>-2.5</c>.</summary>
    public override string ToString()
    {
        if (IsZero)
            return "0";
        var digits = BigInteger.Abs(Unscaled).ToString(CultureInfo.InvariantCulture);
        var builder = new StringBuilder(digits.Length + Math.Abs(Scale) + 3);
        if (Sign < 0)
            builder.Append('-');
        if (Scale <= 0)
        {
            builder.Append(digits).Append('0', -Scale);
        }
        else if (Scale >= digits.Length)
        {
            builder.Append("0.").Append('0', Scale - digits.Length).Append(digits);
        }
        else
        {
            builder.Append(digits, 0, digits.Length - Scale).Append('.').Append(digits, digits.Length - Scale, Scale);
        }
        return builder.ToString();
    }

    public string ToString(string? format, IFormatProvider? formatProvider) => ToString();

    private static (BigInteger Left, BigInteger Right, int Scale) Align(ExactNumber left, ExactNumber right)
    {
        if (left.Scale == right.Scale)
            return (left.Unscaled, right.Unscaled, left.Scale);
        return left.Scale > right.Scale
            ? (left.Unscaled, right.Unscaled * Pow10(left.Scale - right.Scale), left.Scale)
            : (left.Unscaled * Pow10(right.Scale - left.Scale), right.Unscaled, right.Scale);
    }

    /// <summary>The number of decimal digits of a non-negative integer (1 for zero).</summary>
    internal static int DigitCount(BigInteger value)
    {
        if (value.IsZero)
            return 1;
        var estimate = (int)((value.GetBitLength() - 1) * Log10Of2) + 1;
        return value >= Pow10(estimate) ? estimate + 1 : estimate;
    }

    private static readonly BigInteger[] SmallPowers = BuildPowers();

    private static BigInteger[] BuildPowers()
    {
        var powers = new BigInteger[64];
        powers[0] = BigInteger.One;
        for (var index = 1; index < powers.Length; index++)
            powers[index] = powers[index - 1] * 10;
        return powers;
    }

    internal static BigInteger Pow10(int exponent) =>
        exponent < SmallPowers.Length ? SmallPowers[exponent] : BigInteger.Pow(10, exponent);

    private static bool IsJsonNumber(string text)
    {
        var index = 0;
        if (text[index] == '-')
            index++;
        if (index >= text.Length)
            return false;
        if (text[index] == '0')
        {
            index++;
        }
        else if (text[index] is >= '1' and <= '9')
        {
            while (index < text.Length && char.IsAsciiDigit(text[index]))
                index++;
        }
        else
        {
            return false;
        }

        if (index < text.Length && text[index] == '.')
        {
            index++;
            var start = index;
            while (index < text.Length && char.IsAsciiDigit(text[index]))
                index++;
            if (index == start)
                return false;
        }

        if (index < text.Length && text[index] is 'e' or 'E')
        {
            index++;
            if (index < text.Length && text[index] is '+' or '-')
                index++;
            var start = index;
            while (index < text.Length && char.IsAsciiDigit(text[index]))
                index++;
            if (index == start)
                return false;
        }

        return index == text.Length;
    }
}

/// <summary>How a number is rounded.</summary>
public enum NumberRounding
{
    /// <summary>To the nearest; a tie away from zero: 2.5 → 3, -2.5 → -3.</summary>
    HalfAwayFromZero,

    /// <summary>To the nearest; a tie to the even neighbour: 2.5 → 2, 3.5 → 4.</summary>
    HalfEven,

    /// <summary>To the nearest; a tie toward positive infinity: 2.5 → 3, -2.5 → -2.</summary>
    HalfUp,

    /// <summary>To the nearest; a tie toward negative infinity: 2.5 → 2, -2.5 → -3.</summary>
    HalfDown,

    /// <summary>Away from zero: 2.1 → 3, -2.1 → -3.</summary>
    Up,

    /// <summary>Toward zero: 2.9 → 2, -2.9 → -2.</summary>
    Down,

    /// <summary>Toward positive infinity: 2.1 → 3, -2.9 → -2.</summary>
    Ceiling,

    /// <summary>Toward negative infinity: 2.9 → 2, -2.1 → -3.</summary>
    Floor
}
