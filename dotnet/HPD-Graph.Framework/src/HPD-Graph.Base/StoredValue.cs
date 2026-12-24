using System.Globalization;
using System.Text.Json;
using HPD.Graph.Abstractions.Artifacts;

namespace HPD.Graph.Base;

/// <summary>
/// Writes values as JSON that says their types, so that what is read back is what was written: 0.5 is a double again,
/// and a list of texts a list of texts. A value of another type is refused, never changed into something like it.
/// </summary>
internal static class StoredValue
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
        ..Collections<Dictionary<string, object>>("object", (writer, value) => Write(writer, value), json => (Dictionary<string, object>)Read(json)!),
        ..Collections<object>("any", (writer, value) => Write(writer, value), json => Read(json)!),
    ];

    private static readonly Dictionary<Type, Kind> ByType = Kinds.ToDictionary(kind => kind.Type);
    private static readonly Dictionary<string, Kind> ByName = Kinds.ToDictionary(kind => kind.Name, StringComparer.Ordinal);

    internal static string ToJson(IReadOnlyDictionary<string, object> values)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteObject(writer, values);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static Dictionary<string, object> FromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ReadObject(document.RootElement);
    }

    /// <summary>Artifact versions by artifact, as pairs: a key has parts of its own.</summary>
    internal static string ToJson(IReadOnlyDictionary<ArtifactKey, string> versions) => ToJson(
        new Dictionary<string, object>
        {
            ["versions"] = versions.Select(pair => (object)new Dictionary<string, object>
            {
                ["path"] = pair.Key.Path.ToArray(),
                ["partition"] = pair.Key.Partition?.Dimensions.ToArray()!,
                ["version"] = pair.Value,
            }).ToList(),
        });

    internal static Dictionary<ArtifactKey, string> ToVersions(string json) =>
        ((List<object>)FromJson(json)["versions"]).Cast<Dictionary<string, object>>().ToDictionary(
            pair => new ArtifactKey
            {
                Path = (string[])pair["path"],
                Partition = pair["partition"] is string[] dimensions ? new PartitionKey { Dimensions = dimensions } : null,
            },
            pair => (string)pair["version"]);

    private static void Write(Utf8JsonWriter writer, object? value)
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
                WriteItems(writer, items, Write);
                return;
            case Dictionary<string, object> pairs when !pairs.ContainsKey(TypeProperty):
                WriteObject(writer, pairs);
                return;
        }

        if (!ByType.TryGetValue(value.GetType(), out var kind))
        {
            throw new NotSupportedException(
                $"A value of type '{value.GetType()}' cannot be kept in HPD.Base. Return text, numbers, dates, and arrays, " +
                "lists or dictionaries of them.");
        }

        writer.WriteStartObject();
        writer.WriteString(TypeProperty, kind.Name);
        writer.WritePropertyName(ValueProperty);
        kind.Write(writer, value);
        writer.WriteEndObject();
    }

    private static object? Read(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => json.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => json.GetInt32(),
        JsonValueKind.Array => json.EnumerateArray().Select(item => Read(item)!).ToList(),
        _ => json.TryGetProperty(TypeProperty, out var type)
            ? ByName.TryGetValue(type.GetString()!, out var kind)
                ? kind.Read(json.GetProperty(ValueProperty))
                : throw new JsonException($"Unknown type '{type.GetString()}' of a stored value.")
            : ReadObject(json),
    };

    private static void WriteObject(Utf8JsonWriter writer, IEnumerable<KeyValuePair<string, object>> pairs)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in pairs)
        {
            writer.WritePropertyName(key);
            Write(writer, value);
        }
        writer.WriteEndObject();
    }

    private static Dictionary<string, object> ReadObject(JsonElement json) =>
        json.EnumerateObject().ToDictionary(property => property.Name, property => Read(property.Value)!);

    private static void WriteItems<T>(Utf8JsonWriter writer, IEnumerable<T> items, Action<Utf8JsonWriter, T> write)
    {
        writer.WriteStartArray();
        foreach (var item in items)
            write(writer, item);
        writer.WriteEndArray();
    }

    private static IEnumerable<Kind> Number<T>(string name) where T : ISpanFormattable, ISpanParsable<T> => Of<T>(
        name,
        // The shortest text that reads back as the same number; a decimal keeps its trailing zeros.
        number => number.ToString(null, CultureInfo.InvariantCulture),
        text => T.Parse(text, CultureInfo.InvariantCulture));

    private static IEnumerable<Kind> Of<T>(string name, Func<T, string> toText, Func<string, T> fromText) => Collections<T>(
        name,
        (writer, value) =>
        {
            if (value is null)
                writer.WriteNullValue();
            else
                writer.WriteStringValue(toText(value));
        },
        json => json.ValueKind == JsonValueKind.Null ? default! : fromText(json.GetString()!));

    private static IEnumerable<Kind> Collections<T>(string name, Action<Utf8JsonWriter, T> write, Func<JsonElement, T> read)
    {
        // A dictionary that has a key named like the type property is written as pairs, as every typed dictionary is.
        if (typeof(T) != typeof(object) && typeof(T) != typeof(Dictionary<string, object>))
            yield return new(name, typeof(T), (writer, value) => write(writer, (T)value), json => read(json)!);
        yield return new(name + "[]", typeof(T[]),
            (writer, value) => WriteItems(writer, (T[])value, write),
            json => json.EnumerateArray().Select(read).ToArray());
        yield return new($"list<{name}>", typeof(List<T>),
            (writer, value) => WriteItems(writer, (List<T>)value, write),
            json => json.EnumerateArray().Select(read).ToList());
        yield return new($"map<{name}>", typeof(Dictionary<string, T>),
            (writer, value) =>
            {
                writer.WriteStartArray();
                foreach (var (key, item) in (Dictionary<string, T>)value)
                {
                    writer.WriteStartArray();
                    writer.WriteStringValue(key);
                    write(writer, item);
                    writer.WriteEndArray();
                }
                writer.WriteEndArray();
            },
            json => json.EnumerateArray().ToDictionary(pair => pair[0].GetString()!, pair => read(pair[1])));
    }

    private sealed record Kind(string Name, Type Type, Action<Utf8JsonWriter, object> Write, Func<JsonElement, object> Read);
}
