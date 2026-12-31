using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>Reads, writes and describes one member value without reflection.</summary>
public sealed class SettingsCodec<V>
{
    /// <summary>Creates a codec.</summary>
    public SettingsCodec(Func<JsonElement, string, V> read, Action<Utf8JsonWriter, V> write, Func<JsonObject> schema, Type? wholeValueType = null)
    {
        Read = read; Write = write; Schema = schema; WholeValueType = wholeValueType;
    }

    /// <summary>Gets the record type when this codec reads a nested whole value (so a schema exporter can name it); otherwise null.</summary>
    public Type? WholeValueType { get; }

    /// <summary>Reads a value, throwing <see cref="AgentRunConfigurationException"/> with the given path when the JSON does not fit.</summary>
    public Func<JsonElement, string, V> Read { get; }

    /// <summary>Writes a value.</summary>
    public Action<Utf8JsonWriter, V> Write { get; }

    /// <summary>Creates a fresh JSON schema fragment.</summary>
    public Func<JsonObject> Schema { get; }
}

/// <summary>Built-in codecs the generated <c>Members</c> table refers to.</summary>
public static class SettingsCodecs
{
    private static AgentRunConfigurationException Invalid(string path) =>
        Settings.Error("override_invalid_value", path, $"{path}: the value does not have the expected type.");

    private static SettingsCodec<V> Number<V>(Func<JsonElement, (bool, V)> read, Action<Utf8JsonWriter, V> write, string type = "integer") => new(
        (e, path) => { if (e.ValueKind == JsonValueKind.Number) { var (ok, v) = read(e); if (ok) return v; } throw Invalid(path); },
        write, () => new JsonObject { ["type"] = type });

    public static SettingsCodec<bool> Boolean { get; } = new(
        (e, path) => e.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw Invalid(path) },
        (w, v) => w.WriteBooleanValue(v), () => new JsonObject { ["type"] = "boolean" });
    public static SettingsCodec<byte> Byte { get; } = Number<byte>(e => (e.TryGetByte(out var v), v), (w, v) => w.WriteNumberValue(v));
    public static SettingsCodec<sbyte> SByte { get; } = Number<sbyte>(e => (e.TryGetSByte(out var v), v), (w, v) => w.WriteNumberValue(v));
    public static SettingsCodec<short> Int16 { get; } = Number<short>(e => (e.TryGetInt16(out var v), v), (w, v) => w.WriteNumberValue(v));
    public static SettingsCodec<ushort> UInt16 { get; } = Number<ushort>(e => (e.TryGetUInt16(out var v), v), (w, v) => w.WriteNumberValue(v));
    public static SettingsCodec<int> Int32 { get; } = Number<int>(e => (e.TryGetInt32(out var v), v), (w, v) => w.WriteNumberValue(v));
    public static SettingsCodec<uint> UInt32 { get; } = Number<uint>(e => (e.TryGetUInt32(out var v), v), (w, v) => w.WriteNumberValue(v));
    public static SettingsCodec<long> Int64 { get; } = Number<long>(e => (e.TryGetInt64(out var v), v), (w, v) => w.WriteNumberValue(v));
    public static SettingsCodec<ulong> UInt64 { get; } = Number<ulong>(e => (e.TryGetUInt64(out var v), v), (w, v) => w.WriteNumberValue(v));
    public static SettingsCodec<float> Single { get; } = Number<float>(e => (e.TryGetSingle(out var v), v), (w, v) => w.WriteNumberValue(v), "number");
    public static SettingsCodec<double> Double { get; } = Number<double>(e => (e.TryGetDouble(out var v), v), (w, v) => w.WriteNumberValue(v), "number");
    public static SettingsCodec<decimal> Decimal { get; } = Number<decimal>(e => (e.TryGetDecimal(out var v), v), (w, v) => w.WriteNumberValue(v), "number");

    public static SettingsCodec<string> String { get; } = new(
        (e, path) => e.ValueKind == JsonValueKind.String ? e.GetString()! : throw Invalid(path),
        (w, v) => w.WriteStringValue(v), () => new JsonObject { ["type"] = "string" });

    /// <summary>A duration written as an invariant "c" string such as <c>00:01:30</c>.</summary>
    public static SettingsCodec<TimeSpan> TimeSpan { get; } = new(
        (e, path) => e.ValueKind == JsonValueKind.String && System.TimeSpan.TryParseExact(e.GetString(), "c", CultureInfo.InvariantCulture, out var v) ? v : throw Invalid(path),
        (w, v) => w.WriteStringValue(v.ToString("c", CultureInfo.InvariantCulture)), () => new JsonObject { ["type"] = "string", ["format"] = "duration" });

    /// <summary>The folders an agent may use: one access for all of them, or an access per folder name.</summary>
    public static SettingsCodec<AgentFileAccess> FileAccess { get; } = new(
        (e, path) => ReadWith(e, path, FileAccessConverter),
        (w, v) => FileAccessConverter.Write(w, v, ConverterOptions),
        () => new JsonObject
        {
            ["oneOf"] = new JsonArray(FolderAccessSchema(),
                new JsonObject { ["type"] = "object", ["additionalProperties"] = FolderAccessSchema() }),
        });

    /// <summary>The names of the services an agent may use.</summary>
    public static SettingsCodec<AgentServiceNames> ServiceNames { get; } = new(
        (e, path) => ReadWith(e, path, ServiceNamesConverter),
        (w, v) => ServiceNamesConverter.Write(w, v, ConverterOptions),
        () => new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } });

    /// <summary>A desktop: <c>false</c>, <c>true</c> for the default one, or a name.</summary>
    public static SettingsCodec<AgentDesktopChoice> DesktopChoice { get; } = new(
        (e, path) => ReadWith(e, path, DesktopChoiceConverter),
        (w, v) => DesktopChoiceConverter.Write(w, v, ConverterOptions),
        () => new JsonObject { ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "boolean" }, new JsonObject { ["type"] = "string" }) });

    // The converters do not read their options; the default ones need code generated while running.
    private static JsonSerializerOptions ConverterOptions { get; } = new();
    private static AgentFileAccessJsonConverter FileAccessConverter { get; } = new();
    private static AgentDesktopChoiceJsonConverter DesktopChoiceConverter { get; } = new();
    private static AgentServiceNamesJsonConverter ServiceNamesConverter { get; } = new();

    private static JsonObject FolderAccessSchema() =>
        new() { ["type"] = "string", ["enum"] = new JsonArray("none", "readOnly", "readWrite") };

    private static V ReadWith<V>(JsonElement element, string path, System.Text.Json.Serialization.JsonConverter<V> converter)
    {
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(element.GetRawText()));
        reader.Read();
        try { return converter.Read(ref reader, typeof(V), ConverterOptions)!; }
        catch (JsonException exception) { throw Settings.Error("override_invalid_value", path, $"{path}: {exception.Message}"); }
    }

    /// <summary>An enum written by camel-case member name; numbers are refused and names match in any letter case.</summary>
    public static SettingsCodec<E> Enum<E>() where E : struct, Enum => new(
        (e, path) => e.ValueKind == JsonValueKind.String && System.Enum.TryParse<E>(e.GetString(), true, out var v) && System.Enum.IsDefined(v) ? v : throw Invalid(path),
        (w, v) => w.WriteStringValue(EnumName(v)),
        () => { var values = new JsonArray(); foreach (var name in System.Enum.GetNames<E>()) values.Add((JsonNode?)JsonValue.Create(JsonNamingPolicy.CamelCase.ConvertName(name))); return new JsonObject { ["type"] = "string", ["enum"] = values }; });

    internal static string EnumName<E>(E value) where E : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    /// <summary>
    /// A nested <see cref="SettingsValueAttribute"/> record read as one value with its own strict reader: camel-case members, unknown,
    /// duplicate, null and mistyped members rejected with the full path. Members the JSON omits keep the record's own defaults.
    /// </summary>
    public static SettingsCodec<V> Whole<V>() where V : class, ISettings<V>, new() => new(
        (e, path) => Settings.FromJson<V>(e, path),
        (w, v) => Settings.WriteJson(w, v),
        () => Settings.ValueSchema<V>(), typeof(V));

    /// <summary>
    /// A record read and written by System.Text.Json through the agent configuration context (<c>[SettingsJson]</c> records: polymorphic
    /// triggers, strategies and client settings the strict member reader cannot walk), or, for a record of another assembly, through the
    /// source-generated context that assembly registered (<see cref="Serialization.HpdAgentJsonUtilities.RegisterTypeInfoResolver"/>).
    /// A run that sets the member replaces it as a unit. Unknown members and a wrong shape are refused with the member's path.
    /// </summary>
    public static SettingsCodec<V> Json<V>() where V : class => new(
        (e, path) =>
        {
            try { return JsonSerializer.Deserialize(e, TypeInfo<V>()) ?? throw Invalid(path); }
            catch (JsonException exception) { throw Settings.Error("override_invalid_value", path, $"{path}: {exception.Message}"); }
        },
        (w, v) => JsonSerializer.Serialize(w, v, TypeInfo<V>()),
        () => new JsonObject { ["type"] = "object" }, typeof(V));

    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<V> TypeInfo<V>() =>
        (System.Text.Json.Serialization.Metadata.JsonTypeInfo<V>)(HPDJsonContext.Default.GetTypeInfo(typeof(V))
            ?? Serialization.HpdAgentJsonUtilities.DefaultOptions.GetTypeInfo(typeof(V)));

    /// <summary>A map from names to scalar values written as a JSON object; a value <paramref name="value"/> cannot read is refused with the entry's path.</summary>
    public static SettingsCodec<ImmutableDictionary<string, V>?> Map<V>(SettingsCodec<V> value) => new(
        (e, path) =>
        {
            if (e.ValueKind != JsonValueKind.Object) throw Invalid(path);
            var builder = ImmutableDictionary.CreateBuilder<string, V>(StringComparer.Ordinal);
            foreach (var property in e.EnumerateObject())
            {
                if (!builder.TryAdd(property.Name, value.Read(property.Value, $"{path}.{property.Name}")))
                    throw Settings.Error("override_duplicate_member", $"{path}.{property.Name}", $"{path}.{property.Name} is given more than once.");
            }
            return builder.ToImmutable();
        },
        (w, v) =>
        {
            w.WriteStartObject();
            if (v is not null) foreach (var pair in v) { w.WritePropertyName(pair.Key); value.Write(w, pair.Value); }
            w.WriteEndObject();
        },
        () => new JsonObject { ["type"] = "object", ["additionalProperties"] = value.Schema() });

    /// <summary>Wraps a value codec for a <c>V?</c> member; JSON <c>null</c> is handled by the member before the codec runs.</summary>
    public static SettingsCodec<V?> Nullable<V>(SettingsCodec<V> inner) where V : struct => new(
        (e, path) => inner.Read(e, path),
        (w, v) => { if (v is null) w.WriteNullValue(); else inner.Write(w, v.Value); },
        inner.Schema);

    /// <summary>An <see cref="ImmutableArray{T}"/> written as a JSON array.</summary>
    public static SettingsCodec<ImmutableArray<U>> List<U>(SettingsCodec<U> item) => new(
        (e, path) =>
        {
            if (e.ValueKind != JsonValueKind.Array) throw Invalid(path);
            var builder = ImmutableArray.CreateBuilder<U>(); var index = 0;
            foreach (var element in e.EnumerateArray()) builder.Add(item.Read(element, $"{path}[{index++}]"));
            return builder.ToImmutable();
        },
        (w, v) => { w.WriteStartArray(); foreach (var value in v.IsDefault ? ImmutableArray<U>.Empty : v) item.Write(w, value); w.WriteEndArray(); },
        () => new JsonObject { ["type"] = "array", ["items"] = item.Schema() }, item.WholeValueType);

    /// <summary>
    /// A string-to-value map written as a JSON object. Values are read as JSON values (<see cref="JsonElement"/>) and written as the JSON they
    /// are, or through the agent configuration context when they are objects.
    /// </summary>
    public static SettingsCodec<ImmutableDictionary<string, object>?> ObjectMap { get; } = new(
        (e, path) =>
        {
            if (e.ValueKind != JsonValueKind.Object) throw Invalid(path);
            var builder = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.Ordinal);
            foreach (var property in e.EnumerateObject())
                if (!builder.TryAdd(property.Name, property.Value.Clone()))
                    throw Settings.Error("override_duplicate_member", $"{path}.{property.Name}", $"{path}.{property.Name} is given more than once.");
            return builder.ToImmutable();
        },
        (w, v) =>
        {
            w.WriteStartObject();
            if (v is not null)
                foreach (var pair in v)
                {
                    w.WritePropertyName(pair.Key);
                    switch (pair.Value)
                    {
                        case null: w.WriteNullValue(); break;
                        case JsonElement element: element.WriteTo(w); break;
                        case string text: w.WriteStringValue(text); break;
                        case bool flag: w.WriteBooleanValue(flag); break;
                        default: JsonSerializer.Serialize(w, pair.Value, HPDJsonContext.Default.Options.GetTypeInfo(pair.Value.GetType())); break;
                    }
                }
            w.WriteEndObject();
        },
        () => new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject() });
}
