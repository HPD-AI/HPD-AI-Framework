using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using HPD.Graph.Abstractions.Context;

namespace HPD.Graph.Core.Orchestration;

/// <summary>
/// Finds the values a condition names and compares them. Values of different kinds (text, number, boolean, list,
/// object) are never equal or ordered.
/// </summary>
internal static class ConditionValues
{
    internal enum Kind { Null, Boolean, Number, Text, List, Object }

    /// <summary>
    /// Reads a path: a field of the source node's outputs (nested fields separated by dots), <c>$nodes.id.field</c>
    /// for another node's output, or <c>$input.field</c> for the graph's input. A key that itself holds dots is
    /// preferred over reading it as nested fields.
    /// </summary>
    internal static bool TryRead(
        string? path,
        IReadOnlyDictionary<string, object>? nodeOutputs,
        IGraphContext? context,
        out object? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (path.StartsWith("$nodes.", StringComparison.Ordinal))
        {
            var parts = path.Split('.', 3);
            if (context is null || parts.Length < 3)
                return false;
            var channel = GraphOutputChannels.Name(parts[1]);
            return context.Channels.Contains(channel) &&
                context.Channels[channel].Get<Dictionary<string, object>>() is { } outputs &&
                TryReadFrom(outputs, parts[2], out value);
        }

        if (path.StartsWith("$input.", StringComparison.Ordinal))
        {
            if (context is null)
                return false;
            var rest = path["$input.".Length..];
            if (context.Channels.Contains($"input:{rest}"))
            {
                value = context.Channels[$"input:{rest}"].Get<object>();
                return true;
            }
            var dot = rest.IndexOf('.');
            return dot > 0 && context.Channels.Contains($"input:{rest[..dot]}") &&
                TryReadFrom(context.Channels[$"input:{rest[..dot]}"].Get<object>(), rest[(dot + 1)..], out value);
        }

        return nodeOutputs is not null && TryReadFrom(nodeOutputs, path, out value);
    }

    private static bool TryReadFrom(object? container, string path, out object? value)
    {
        if (TryMember(container, path, out value))
            return true;
        for (var dot = path.IndexOf('.'); dot > 0; dot = path.IndexOf('.', dot + 1))
        {
            if (TryMember(container, path[..dot], out var next) && TryReadFrom(next, path[(dot + 1)..], out value))
                return true;
        }
        value = null;
        return false;
    }

    private static bool TryMember(object? container, string name, out object? value)
    {
        value = null;
        switch (container)
        {
            case IReadOnlyDictionary<string, object> map when map.TryGetValue(name, out var found):
                value = found;
                return true;
            case IDictionary<string, object> map when map.TryGetValue(name, out var found):
                value = found;
                return true;
            case JsonElement { ValueKind: JsonValueKind.Object } element when element.TryGetProperty(name, out var property):
                value = property;
                return true;
            case IDictionary map when map.Contains(name):
                value = map[name];
                return true;
            default:
                return false;
        }
    }

    internal static Kind KindOf(object? value) => value switch
    {
        null => Kind.Null,
        JsonElement element => element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => Kind.Null,
            JsonValueKind.True or JsonValueKind.False => Kind.Boolean,
            JsonValueKind.Number => Kind.Number,
            JsonValueKind.String => Kind.Text,
            JsonValueKind.Array => Kind.List,
            _ => Kind.Object
        },
        bool => Kind.Boolean,
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => Kind.Number,
        string or char or Enum or Guid or Uri or DateTime or DateTimeOffset or TimeSpan or DateOnly or TimeOnly =>
            Kind.Text,
        IDictionary or IReadOnlyDictionary<string, object> => Kind.Object,
        IEnumerable => Kind.List,
        _ => Kind.Object
    };

    internal static string? Text(object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        string text => text,
        IFormattable formattable when value is not Enum => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    private static bool Boolean(object value) =>
        value is JsonElement element ? element.ValueKind == JsonValueKind.True : (bool)value;

    private static int CompareNumbers(object left, object right)
    {
        var first = NumberParts.Read(left);
        var second = NumberParts.Read(right);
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

    private enum NumberKind { NaN, NegativeInfinity, Finite, PositiveInfinity }

    private readonly record struct NumberParts(NumberKind Kind, int Sign, BigInteger Magnitude, string Digits)
    {
        internal static NumberParts Read(object value)
        {
            // Compare the decimal representation of each value. Going through double loses integer
            // and decimal digits, and going through decimal loses the range of JSON and floating point.
            var text = value is JsonElement json
                ? json.GetRawText()
                : ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture);
            var kind = text switch
            {
                "NaN" => NumberKind.NaN,
                "-Infinity" => NumberKind.NegativeInfinity,
                "Infinity" => NumberKind.PositiveInfinity,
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
    }

    internal static IReadOnlyList<object?> Items(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Array } element =>
            element.EnumerateArray().Select(item => (object?)item).ToList(),
        IEnumerable items when value is not string => items.Cast<object?>().ToList(),
        _ => []
    };

    internal static bool AreEqual(object? left, object? right, bool ignoreCase)
    {
        var kind = KindOf(left);
        if (kind != KindOf(right))
            return false;
        return kind switch
        {
            Kind.Null => true,
            Kind.Boolean => Boolean(left!) == Boolean(right!),
            Kind.Number => CompareNumbers(left!, right!) == 0,
            Kind.Text => string.Equals(
                Text(left), Text(right), ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            Kind.List => Items(left) is var first && Items(right) is var second && first.Count == second.Count &&
                first.Zip(second).All(pair => AreEqual(pair.First, pair.Second, ignoreCase)),
            _ => Equals(left, right) ||
                left is JsonElement a && right is JsonElement b && JsonElement.DeepEquals(a, b)
        };
    }

    /// <summary>Orders two numbers or two texts; null for anything else.</summary>
    internal static int? Compare(object? left, object? right, bool ignoreCase)
    {
        var kind = KindOf(left);
        if (kind != KindOf(right))
            return null;
        return kind switch
        {
            Kind.Number => CompareNumbers(left!, right!),
            Kind.Text => string.Compare(
                Text(left), Text(right), ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            _ => null
        };
    }

    internal static bool IsEmpty(object? value) => KindOf(value) switch
    {
        Kind.Null => true,
        Kind.Text => string.IsNullOrWhiteSpace(Text(value)),
        Kind.List => Items(value).Count == 0,
        Kind.Object => value switch
        {
            JsonElement element => !element.EnumerateObject().Any(),
            ICollection collection => collection.Count == 0,
            _ => false
        },
        _ => false
    };
}

/// <summary>The channel a node's outputs are written to.</summary>
internal static class GraphOutputChannels
{
    internal static string Name(string nodeId, int port = 0) => $"node_output:{nodeId}:port:{port}";
}
