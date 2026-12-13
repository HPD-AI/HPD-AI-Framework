using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Orchestration;

namespace HPD.Graph.Core.Expressions;

/// <summary>
/// Reads the values expressions work on and compares them. A value is null, a boolean, a number (any .NET number,
/// a JSON number or an <see cref="ExactNumber"/>), text, a date-time, a date, a duration, a list or an object.
/// Values of different kinds are never equal or ordered.
/// </summary>
internal static class ExpressionValues
{
    internal enum Kind { Null, Boolean, Number, Text, DateTime, Date, Duration, List, Object }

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

    /// <summary>
    /// Reads a field of a value: field names and list indexes separated by dots (<c>items.0.id</c>), and a field name
    /// that is not letters, digits and underscores in brackets with quotes (<c>meta["content-type"]</c>). A key that
    /// itself holds dots is preferred over reading it as nested fields.
    /// </summary>
    internal static bool TryReadFrom(object? container, string path, out object? value)
    {
        value = null;
        if (path.StartsWith("[\"", StringComparison.Ordinal))
        {
            var close = path.IndexOf("\"]", 2, StringComparison.Ordinal);
            if (close < 0 || !TryMember(container, path[2..close], out var inner))
                return false;
            var after = path[(close + 2)..];
            if (after.Length == 0)
            {
                value = inner;
                return true;
            }
            return (after[0] == '.' ? TryReadFrom(inner, after[1..], out value) : after[0] == '[' && TryReadFrom(inner, after, out value));
        }

        if (TryMember(container, path, out value))
            return true;
        for (var index = 1; index < path.Length; index++)
        {
            if (path[index] is not ('.' or '['))
                continue;
            var rest = path[index] == '.' ? path[(index + 1)..] : path[index..];
            if (rest.Length > 0 && TryMember(container, path[..index], out var next) && TryReadFrom(next, rest, out value))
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
            case JsonElement { ValueKind: JsonValueKind.Array } array when IsIndex(name, out var index) && index < array.GetArrayLength():
                value = array[index];
                return true;
            case IDictionary map when map.Contains(name):
                value = map[name];
                return true;
            case IList list when IsIndex(name, out var index) && index < list.Count:
                value = list[index];
                return true;
            case IReadOnlyList<object?> list when IsIndex(name, out var index) && index < list.Count:
                value = list[index];
                return true;
            default:
                return false;
        }
    }

    private static bool IsIndex(string name, out int index) =>
        int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out index) &&
        (name.Length == 1 || name[0] != '0');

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
        ExactNumber or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
            or System.Numerics.BigInteger or Int128 or UInt128 => Kind.Number,
        DateTime or DateTimeOffset => Kind.DateTime,
        DateOnly => Kind.Date,
        TimeSpan => Kind.Duration,
        string or char or Enum or Guid or Uri or TimeOnly => Kind.Text,
        IDictionary or IReadOnlyDictionary<string, object> => Kind.Object,
        IEnumerable => Kind.List,
        _ => Kind.Object
    };

    internal static ExpressionTypes TypeOf(Kind kind) => kind switch
    {
        Kind.Null => ExpressionTypes.Null,
        Kind.Boolean => ExpressionTypes.Boolean,
        Kind.Number => ExpressionTypes.Number,
        Kind.Text => ExpressionTypes.Text,
        Kind.DateTime => ExpressionTypes.DateTime,
        Kind.Date => ExpressionTypes.Date,
        Kind.Duration => ExpressionTypes.Duration,
        Kind.List => ExpressionTypes.List,
        _ => ExpressionTypes.Object
    };

    /// <summary>The name of a value's type, for messages.</summary>
    internal static string Describe(Kind kind) => kind switch
    {
        Kind.DateTime => "date-time",
        _ => kind.ToString().ToLowerInvariant()
    };

    internal static string? Text(object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        string text => text,
        IFormattable formattable when value is not Enum => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    internal static bool Boolean(object value) =>
        value is JsonElement element ? element.ValueKind == JsonValueKind.True : (bool)value;

    /// <summary>A number value as an exact number.</summary>
    internal static ExactNumber Number(object value) =>
        value as ExactNumber? ?? ExactNumber.FromParts(NumberParts.Read(value));

    private static int CompareNumbers(object left, object right) =>
        NumberParts.Compare(NumberParts.Read(left), NumberParts.Read(right));

    internal static IReadOnlyList<object?> Items(object? value) => value switch
    {
        IReadOnlyList<object?> list => list,
        JsonElement { ValueKind: JsonValueKind.Array } element =>
            element.EnumerateArray().Select(item => (object?)item).ToList(),
        IEnumerable items when value is not string => items.Cast<object?>().ToList(),
        _ => []
    };

    /// <summary>The fields of an object value, when they can be read.</summary>
    internal static IReadOnlyList<KeyValuePair<string, object?>>? Members(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Object } element =>
            element.EnumerateObject().Select(property => new KeyValuePair<string, object?>(property.Name, property.Value)).ToList(),
        IReadOnlyDictionary<string, object> map => map.Select(pair => new KeyValuePair<string, object?>(pair.Key, pair.Value)).ToList(),
        IDictionary map => map.Keys.Cast<object>().Select(key => new KeyValuePair<string, object?>(Text(key)!, map[key])).ToList(),
        _ => null
    };

    /// <summary>Deep equality. Values of different kinds are not equal.</summary>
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
            Kind.DateTime or Kind.Date or Kind.Duration => Compare(left, right, ignoreCase) == 0,
            Kind.List => Items(left) is var first && Items(right) is var second && first.Count == second.Count &&
                first.Zip(second).All(pair => AreEqual(pair.First, pair.Second, ignoreCase)),
            _ => ObjectsAreEqual(left!, right!, ignoreCase)
        };
    }

    private static bool ObjectsAreEqual(object left, object right, bool ignoreCase)
    {
        if (Equals(left, right))
            return true;
        if (Members(left) is not { } first || Members(right) is not { } second || first.Count != second.Count)
            return false;
        var byName = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in second)
            byName[name] = value;
        return first.All(pair => byName.TryGetValue(pair.Key, out var other) && AreEqual(pair.Value, other, ignoreCase));
    }

    /// <summary>Orders two values of one ordered kind; null for anything else.</summary>
    internal static int? Compare(object? left, object? right, bool ignoreCase)
    {
        var kind = KindOf(left);
        if (kind != KindOf(right))
            return null;
        return kind switch
        {
            Kind.Number => CompareNumbers(left!, right!),
            Kind.Text => Math.Sign(string.Compare(
                Text(left), Text(right), ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)),
            Kind.DateTime => Instant(left!).CompareTo(Instant(right!)),
            Kind.Date => ((DateOnly)left!).CompareTo((DateOnly)right!),
            Kind.Duration => ((TimeSpan)left!).CompareTo((TimeSpan)right!),
            _ => null
        };
    }

    // A date-time without an offset is taken as UTC.
    private static DateTimeOffset Instant(object value) => value switch
    {
        DateTimeOffset offset => offset,
        DateTime { Kind: DateTimeKind.Unspecified } time => new DateTimeOffset(time, TimeSpan.Zero),
        DateTime time => new DateTimeOffset(time.ToUniversalTime(), TimeSpan.Zero),
        _ => throw new InvalidOperationException($"{value} is not a date-time.")
    };

    /// <summary>Null, blank text, an empty list or an object without fields.</summary>
    internal static bool IsEmpty(object? value) => KindOf(value) switch
    {
        Kind.Null => true,
        Kind.Text => string.IsNullOrWhiteSpace(Text(value)),
        Kind.List => Items(value).Count == 0,
        Kind.Object => value switch
        {
            JsonElement element => !element.EnumerateObject().Any(),
            ICollection collection => collection.Count == 0,
            _ => Members(value) is { Count: 0 }
        },
        _ => false
    };

    /// <summary>
    /// A value written as JSON: numbers exactly, date-times in ISO 8601 with their offset, dates as
    /// <c>yyyy-MM-dd</c>, durations in ISO 8601 (<c>PT5M</c>). A missing value is written as null.
    /// </summary>
    internal static JsonElement ToJson(object? value, OperatorCall call)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, value, call);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void Write(Utf8JsonWriter writer, object? value, OperatorCall call)
    {
        if (value is Missing)
        {
            writer.WriteNullValue();
            return;
        }
        switch (KindOf(value))
        {
            case Kind.Null:
                writer.WriteNullValue();
                return;
            case Kind.Boolean:
                writer.WriteBooleanValue(Boolean(value!));
                return;
            case Kind.Number:
                if (value is JsonElement number)
                    number.WriteTo(writer);
                else
                    writer.WriteRawValue(Number(value!).ToString(), skipInputValidation: true);
                return;
            case Kind.Text:
                writer.WriteStringValue(Text(value));
                return;
            case Kind.DateTime:
                writer.WriteStringValue(value is DateTimeOffset offset
                    ? offset.ToString("O", CultureInfo.InvariantCulture)
                    : ((DateTime)value!).ToString("O", CultureInfo.InvariantCulture));
                return;
            case Kind.Date:
                writer.WriteStringValue(((DateOnly)value!).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                return;
            case Kind.Duration:
                writer.WriteStringValue(IsoDuration((TimeSpan)value!));
                return;
            case Kind.List:
                writer.WriteStartArray();
                foreach (var item in Items(value))
                    Write(writer, item, call);
                writer.WriteEndArray();
                return;
            default:
                if (value is JsonElement element)
                {
                    element.WriteTo(writer);
                    return;
                }
                var members = Members(value) ?? throw call.Error(ExpressionErrorCode.TypeMismatch,
                    $"A {value!.GetType().Name} cannot be written as JSON; pass its fields instead.");
                writer.WriteStartObject();
                foreach (var (name, member) in members)
                {
                    writer.WritePropertyName(name);
                    Write(writer, member, call);
                }
                writer.WriteEndObject();
                return;
        }
    }

    /// <summary>A duration in ISO 8601: days, hours, minutes and seconds, such as <c>P1DT2H</c> or <c>PT0.5S</c>.</summary>
    internal static string IsoDuration(TimeSpan duration)
    {
        if (duration == TimeSpan.Zero)
            return "PT0S";
        var builder = new StringBuilder();
        if (duration < TimeSpan.Zero)
        {
            builder.Append('-');
            duration = duration.Duration();
        }
        builder.Append('P');
        if (duration.Days > 0)
            builder.Append(duration.Days.ToString(CultureInfo.InvariantCulture)).Append('D');
        var time = duration - TimeSpan.FromDays(duration.Days);
        if (time > TimeSpan.Zero)
        {
            builder.Append('T');
            if (time.Hours > 0)
                builder.Append(time.Hours.ToString(CultureInfo.InvariantCulture)).Append('H');
            if (time.Minutes > 0)
                builder.Append(time.Minutes.ToString(CultureInfo.InvariantCulture)).Append('M');
            var seconds = time - new TimeSpan(time.Hours, time.Minutes, 0);
            if (seconds > TimeSpan.Zero)
            {
                builder.Append(ExactNumber.Create(seconds.Ticks, 7).ToString()).Append('S');
            }
        }
        return builder.ToString();
    }

    /// <summary>
    /// A value as text, for text built with <c>${...}</c>: strings as they are, numbers without exponent noise,
    /// booleans as <c>true</c>/<c>false</c>, date-times, dates and durations in ISO 8601, and null as empty text.
    /// A list or object is <c>type_mismatch</c>.
    /// </summary>
    internal static string ToText(object? value, string what) => KindOf(value) switch
    {
        Kind.Null => "",
        Kind.Text => Text(value)!,
        Kind.Number => Number(value!).ToString(),
        Kind.Boolean => Boolean(value!) ? "true" : "false",
        Kind.DateTime => value is DateTimeOffset offset
            ? offset.ToString("O", CultureInfo.InvariantCulture)
            : ((DateTime)value!).ToString("O", CultureInfo.InvariantCulture),
        Kind.Date => ((DateOnly)value!).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        Kind.Duration => IsoDuration((TimeSpan)value!),
        var kind => throw new ExpressionException(ExpressionErrorCode.TypeMismatch,
            $"'{what}' is {Describe(kind)}, which is not inserted into text; pass it as a whole value instead.")
    };
}
