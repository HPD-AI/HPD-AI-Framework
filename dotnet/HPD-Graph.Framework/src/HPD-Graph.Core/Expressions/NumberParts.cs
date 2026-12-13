using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace HPD.Graph.Core.Expressions;

internal enum NumberKind { NaN, NegativeInfinity, Finite, PositiveInfinity }

/// <summary>
/// The decimal digits of a number, read from its text. Going through <see cref="double"/> loses integer and decimal
/// digits, and going through <see cref="decimal"/> loses the range of JSON and floating point, so numbers are read as
/// written.
/// </summary>
/// <param name="Magnitude">The position of the first significant digit: the value is 0.Digits × 10^Magnitude.</param>
/// <param name="Digits">The significant digits, without leading or trailing zeros. Empty for zero.</param>
internal readonly record struct NumberParts(NumberKind Kind, int Sign, BigInteger Magnitude, string Digits)
{
    internal static NumberParts Read(object value) =>
        Read(value is JsonElement json
            ? json.GetRawText()
            : ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture));

    /// <summary>Reads JSON number text, or the invariant text of a .NET number.</summary>
    internal static NumberParts Read(string text)
    {
        var kind = text switch
        {
            "NaN" => NumberKind.NaN,
            "-Infinity" or "-∞" => NumberKind.NegativeInfinity,
            "Infinity" or "∞" => NumberKind.PositiveInfinity,
            _ => NumberKind.Finite
        };
        if (kind != NumberKind.Finite)
            return new(kind, 0, 0, "");

        var sign = text[0] == '-' ? -1 : 1;
        var mantissa = text.AsSpan(sign == -1 ? 1 : 0);
        var exponentIndex = mantissa.IndexOfAny('e', 'E');
        BigInteger exponent = 0;
        if (exponentIndex >= 0)
        {
            exponent = BigInteger.Parse(mantissa[(exponentIndex + 1)..], NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture);
            mantissa = mantissa[..exponentIndex];
        }

        var point = mantissa.IndexOf('.');
        var digits = point < 0 ? mantissa.ToString() : string.Concat(mantissa[..point], mantissa[(point + 1)..]);
        var significant = digits.TrimStart('0');
        if (significant.Length == 0)
            return new(kind, 0, 0, "");

        var fractionalDigits = point < 0 ? 0 : mantissa.Length - point - 1;
        return new(kind, sign, exponent + significant.Length - fractionalDigits, significant.TrimEnd('0'));
    }

    /// <summary>Orders two numbers by their digits.</summary>
    internal static int Compare(NumberParts first, NumberParts second)
    {
        var order = first.Kind.CompareTo(second.Kind);
        if (order != 0 || first.Kind != NumberKind.Finite)
            return order;

        order = first.Sign.CompareTo(second.Sign);
        if (order != 0 || first.Sign == 0)
            return order;

        // Equal orders of magnitude can be compared lexically: the digits have no trailing zeros,
        // so a shorter prefix represents the lower magnitude.
        order = first.Magnitude.CompareTo(second.Magnitude);
        if (order == 0)
            order = Math.Sign(string.CompareOrdinal(first.Digits, second.Digits));
        return first.Sign * order;
    }
}
