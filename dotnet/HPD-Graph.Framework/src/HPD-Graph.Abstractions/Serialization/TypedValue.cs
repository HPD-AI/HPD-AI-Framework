using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace HPD.Graph.Abstractions.Serialization;

/// <summary>
/// Copies values, and writes them as JSON that says their types, so that a copy and what is read back are what the
/// value was: 0.5 is a double again, and a list of texts a list of texts.
/// </summary>
/// <remarks>
/// That holds for text, truth values, numbers, ids, dates, <see cref="JsonElement"/>, and for arrays, lists and
/// dictionaries with string keys of them. Another collection becomes a <c>List&lt;object&gt;</c> or a
/// <c>Dictionary&lt;string, object&gt;</c> of values that keep their types.
/// </remarks>
public static class TypedValue
{
    // An object with this property is a value with its type; every other object is a dictionary, and one that has a
    // key by this name is written with its type too.
    private const string TypeProperty = "$type";
    private const string ValueProperty = "$value";

    private static readonly IReadOnlyList<Kind> Kinds =
    [
        // Text, truth values and whole numbers of the usual size come first: they are written plainly.
        ..Of<string>("string", text => text, text => text),
        ..Of<bool>("bool", flag => flag ? "true" : "false", bool.Parse),
        ..Number<int>("int"),
        ..Number<long>("long"),
        ..Number<double>("double"),
        ..Number<float>("float"),
        ..Number<decimal>("decimal"),
        ..Number<byte>("byte"),
        ..Number<sbyte>("sbyte"),
        ..Number<short>("short"),
        ..Number<ushort>("ushort"),
        ..Number<uint>("uint"),
        ..Number<ulong>("ulong"),
        ..Of<Guid>("guid", id => id.ToString("D"), Guid.Parse),
        ..Of<DateTime>("datetime", time => time.ToString("O", CultureInfo.InvariantCulture),
            text => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
        ..Of<DateTimeOffset>("datetimeoffset", time => time.ToString("O", CultureInfo.InvariantCulture),
            text => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture)),
        ..Of<TimeSpan>("timespan", time => time.ToString("c", CultureInfo.InvariantCulture),
            text => TimeSpan.ParseExact(text, "c", CultureInfo.InvariantCulture)),
        ..Of<DateOnly>("date", date => date.ToString("O", CultureInfo.InvariantCulture),
            text => DateOnly.ParseExact(text, "O", CultureInfo.InvariantCulture)),
        ..Collections<JsonElement>("json", (writer, json, _) => json.WriteTo(writer), json => json.Clone(), (json, _) => json.Clone()),
        ..Collections<Dictionary<string, object>>("object", Write, json => (Dictionary<string, object>)Read(json)!, (value, path) => (Dictionary<string, object>)Copy(value, path)!),
        ..Collections<object>("any", Write, json => Read(json)!, (value, path) => Copy(value, path)!),
    ];

    private static readonly Dictionary<Type, Kind> ByType = Kinds.ToDictionary(kind => kind.Type);
    private static readonly Dictionary<string, Kind> ByName = Kinds.ToDictionary(kind => kind.Name, StringComparer.Ordinal);

    /// <summary>
    /// A copy that shares nothing that can be changed with <paramref name="value"/>. An enum stays an enum.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value, or one in it, is not a graph value, or contains itself.</exception>
    public static object? Copy(object? value, string? valueName = null) => Copy(value, new Path(valueName ?? "value"));

    /// <summary>
    /// Writes <paramref name="value"/> with the types that JSON does not have. With <paramref name="exactOnly"/> a value
    /// that would not be read back as the type it has is refused; otherwise an enum is written as its name, and another
    /// collection as a list or a dictionary.
    /// </summary>
    /// <exception cref="NotSupportedException"><paramref name="exactOnly"/>, and a type that is not read back.</exception>
    /// <exception cref="InvalidOperationException">The value, or one in it, is not a graph value.</exception>
    public static void Write(Utf8JsonWriter writer, object? value, bool exactOnly)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case string text:
                writer.WriteStringValue(text);
                return;
            case bool flag:
                writer.WriteBooleanValue(flag);
                return;
            case int number:
                writer.WriteNumberValue(number);
                return;
            case List<object> items:
                WriteItems(writer, items, Write, exactOnly);
                return;
            case Dictionary<string, object> pairs when !pairs.ContainsKey(TypeProperty):
                writer.WriteStartObject();
                foreach (var (key, item) in pairs)
                {
                    writer.WritePropertyName(key);
                    Write(writer, item, exactOnly);
                }
                writer.WriteEndObject();
                return;
        }

        if (ByType.TryGetValue(value.GetType(), out var kind))
        {
            writer.WriteStartObject();
            writer.WriteString(TypeProperty, kind.Name);
            writer.WritePropertyName(ValueProperty);
            kind.Write(writer, value, exactOnly);
            writer.WriteEndObject();
        }
        else if (exactOnly)
        {
            throw new NotSupportedException(
                $"A value of type '{value.GetType()}' cannot be kept. Return text, numbers, dates, and arrays, lists or " +
                "dictionaries of them.");
        }
        else if (GraphJsonValue.TryGetPairs(value, out var pairs))
        {
            Write(writer, pairs.ToDictionary(pair => pair.Key, pair => pair.Value!), exactOnly);
        }
        else if (value is IEnumerable items)
        {
            WriteItems(writer, items.Cast<object?>(), Write, exactOnly);
        }
        else
        {
            // An enum, by its name; anything else is refused with the reason.
            GraphJsonValue.Write(writer, value);
        }
    }

    /// <summary>Reads what <see cref="Write(Utf8JsonWriter, object, bool)"/> wrote, or JSON that says no types.</summary>
    public static object? Read(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Array => json.EnumerateArray().Select(item => Read(item)!).ToList(),
        JsonValueKind.Object => TryGetKind(json, out var kind)
            ? kind.Read(json.GetProperty(ValueProperty))
            : json.EnumerateObject().ToDictionary(property => property.Name, property => Read(property.Value)!),
        _ => GraphJsonValue.ToObject(json),
    };

    private static bool TryGetKind(JsonElement json, [NotNullWhen(true)] out Kind? kind)
    {
        kind = null;
        return json.TryGetProperty(TypeProperty, out var type) && type.ValueKind == JsonValueKind.String &&
            json.TryGetProperty(ValueProperty, out _) && json.EnumerateObject().Count() == 2 &&
            ByName.TryGetValue(type.GetString()!, out kind);
    }

    private static object? Copy(object? value, Path path)
    {
        // What cannot be changed is its own copy.
        if (value is null or string or Enum)
            return value;
        if (value is JsonElement json)
            return json.Clone();
        var known = ByType.TryGetValue(value.GetType(), out var kind);
        if (known && kind!.Copy is null)
            return value;

        path.Enter(value);
        object copy;
        if (value is Dictionary<string, object> dictionary)
            copy = dictionary.ToDictionary(pair => pair.Key, pair => Copy(pair.Value, path.At("." + pair.Key))!, dictionary.Comparer);
        else if (known)
            copy = kind!.Copy!(value, path);
        else if (GraphJsonValue.TryGetPairs(value, out var pairs))
            copy = pairs.ToDictionary(pair => pair.Key, pair => Copy(pair.Value, path.At("." + pair.Key))!);
        else if (value is Array { Rank: 1 } array)
            copy = CopyArray(array, path);
        else if (value is IEnumerable items)
            copy = CopyItems(items.Cast<object?>(), path, Copy).ToList();
        else
            throw GraphJsonValue.UnsupportedValue(value, path.Name);
        path.Leave(value);
        return copy;
    }

    // An array of arrays, or of enums, stays one.
    private static object CopyArray(Array array, Path path)
    {
        var copies = CopyItems(array.Cast<object?>(), path, Copy).ToList();
        for (var index = 0; index < copies.Count; index++)
        {
            if (copies[index]?.GetType() != array.GetValue(index)?.GetType())
                return copies;
        }
        var result = (Array)array.Clone();
        for (var index = 0; index < copies.Count; index++)
            result.SetValue(copies[index], index);
        return result;
    }

    private static IEnumerable<T> CopyItems<T>(IEnumerable<T> items, Path path, Func<T, Path, T> copy) =>
        items.Select((item, index) => copy(item, path.At($"[{index}]")));

    private static void WriteItems<T>(Utf8JsonWriter writer, IEnumerable<T> items, Action<Utf8JsonWriter, T, bool> write, bool exactOnly)
    {
        writer.WriteStartArray();
        foreach (var item in items)
            write(writer, item, exactOnly);
        writer.WriteEndArray();
    }

    private static IEnumerable<Kind> Number<T>(string name) where T : ISpanFormattable, ISpanParsable<T> => Of<T>(
        name,
        // The shortest text that reads back as the same number; a decimal keeps its trailing zeros.
        number => number.ToString(null, CultureInfo.InvariantCulture),
        text => T.Parse(text, CultureInfo.InvariantCulture));

    private static IEnumerable<Kind> Of<T>(string name, Func<T, string> toText, Func<string, T> fromText) => Collections<T>(
        name,
        (writer, value, _) =>
        {
            if (value is null)
                writer.WriteNullValue();
            else
                writer.WriteStringValue(toText(value));
        },
        json => json.ValueKind == JsonValueKind.Null ? default! : fromText(json.GetString()!),
        copy: null);

    // A kind for T and for its arrays, lists and dictionaries. Without a way to copy it, a T cannot be changed.
    private static IEnumerable<Kind> Collections<T>(
        string name, Action<Utf8JsonWriter, T, bool> write, Func<JsonElement, T> read, Func<T, Path, T>? copy)
    {
        IEnumerable<T> Items(IEnumerable<T> items, Path path) => copy is null ? items : CopyItems(items, path, copy);

        // A dictionary that has a key named like the type property is written as pairs, as every typed dictionary is.
        if (typeof(T) != typeof(object) && typeof(T) != typeof(Dictionary<string, object>))
            yield return new(name, typeof(T), (writer, value, exactOnly) => write(writer, (T)value, exactOnly), json => read(json)!, null);
        yield return new(name + "[]", typeof(T[]),
            (writer, value, exactOnly) => WriteItems(writer, (T[])value, write, exactOnly),
            json => json.EnumerateArray().Select(read).ToArray(),
            (value, path) => Items((T[])value, path).ToArray());
        yield return new($"list<{name}>", typeof(List<T>),
            (writer, value, exactOnly) => WriteItems(writer, (List<T>)value, write, exactOnly),
            json => json.EnumerateArray().Select(read).ToList(),
            (value, path) => Items((List<T>)value, path).ToList());
        yield return new($"map<{name}>", typeof(Dictionary<string, T>),
            (writer, value, exactOnly) =>
            {
                writer.WriteStartArray();
                foreach (var (key, item) in (Dictionary<string, T>)value)
                {
                    writer.WriteStartArray();
                    writer.WriteStringValue(key);
                    write(writer, item, exactOnly);
                    writer.WriteEndArray();
                }
                writer.WriteEndArray();
            },
            json => json.EnumerateArray().ToDictionary(pair => pair[0].GetString()!, pair => read(pair[1])),
            (value, path) =>
            {
                var pairs = (Dictionary<string, T>)value;
                return pairs.ToDictionary(
                    pair => pair.Key, pair => copy is null ? pair.Value : copy(pair.Value, path.At("." + pair.Key)), pairs.Comparer);
            });
    }

    private sealed record Kind(
        string Name, Type Type, Action<Utf8JsonWriter, object, bool> Write, Func<JsonElement, object> Read, Func<object, Path, object>? Copy);

    /// <summary>Where in a value a copy is, to say it in an error, and what it is inside of, to notice a circle.</summary>
    private sealed class Path(string name, HashSet<object>? inside = null)
    {
        private readonly HashSet<object> _inside = inside ?? new(ReferenceEqualityComparer.Instance);

        internal string Name => name;

        internal Path At(string part) => new(name + part, _inside);

        internal void Enter(object value)
        {
            if (!_inside.Add(value))
                throw GraphJsonValue.CircularValue(name);
        }

        internal void Leave(object value) => _inside.Remove(value);
    }
}
