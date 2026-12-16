using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace HPD.Agent;

/// <summary>Small AOT-safe primitives used by library-generated configuration codecs.</summary>
public static class ConfigJson
{
    public static JsonElement Encode(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) write(writer);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }
    public static T Read<T>(Func<T> read, string path)
    {
        try { return read(); }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException
            && ex is not AgentRunConfigurationException)
        { throw new AgentRunConfigurationException("HarnessConfigInvalidValue", path, "Value does not match the generated configuration contract."); }
    }
    /// <summary>Applies a configuration patch to generated defaults and validates the result.</summary>
    public static T DecodePatch<T>(ConfigContract<T> contract, JsonElement patch, string path) where T : class
    {
        var defaults = contract.CreateDefaults();
        var merged = contract.Merge(contract.Encode(defaults), patch, false, path);
        var result = (T)contract.Decode(merged);
        contract.Validate(result);
        return result;
    }

    public static void Object(JsonElement value, string[] names, string path)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new AgentRunConfigurationException("HarnessConfigInvalidType", path, "Expected an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!seen.Add(property.Name)) throw new AgentRunConfigurationException("HarnessConfigDuplicateProperty", path + "." + property.Name, "Duplicate setting.");
            if (!names.Contains(property.Name, StringComparer.Ordinal))
                throw new AgentRunConfigurationException("HarnessConfigUnknownProperty", path + "." + property.Name, "Unknown setting; names are case-sensitive.");
        }
    }
    public static T EnumValue<T>(JsonElement value) where T : struct, Enum
        => value.ValueKind == JsonValueKind.String && Enum.TryParse<T>(value.GetString(), false, out var parsed) && Enum.IsDefined(parsed)
            ? parsed : throw new JsonException("Invalid enum value.");
    /// <summary>Reads a whole-value setting (<see cref="WholeValueAttribute"/>) through the assembly's JSON context.</summary>
    public static T Whole<T>(JsonElement value) where T : class
        => (T?)value.Deserialize(typeof(T), Serialization.AgentEventJsonContext.Default) ?? throw new JsonException("Null value is not allowed.");
    /// <summary>Writes a whole-value setting (<see cref="WholeValueAttribute"/>) through the assembly's JSON context.</summary>
    public static void WriteWhole<T>(Utf8JsonWriter writer, T value) where T : class
        => JsonSerializer.SerializeToElement(value, typeof(T), Serialization.AgentEventJsonContext.Default).WriteTo(writer);
    /// <summary>Writes a free-form JSON value: JSON elements and nodes, strings, booleans, numbers and null. Anything else is a live object that has no wire form.</summary>
    public static void WriteObject(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case JsonElement element: element.WriteTo(writer); break;
            case System.Text.Json.Nodes.JsonNode node: node.WriteTo(writer); break;
            case string text: writer.WriteStringValue(text); break;
            case bool flag: writer.WriteBooleanValue(flag); break;
            case int number: writer.WriteNumberValue(number); break;
            case long number: writer.WriteNumberValue(number); break;
            case double number: writer.WriteNumberValue(number); break;
            case decimal number: writer.WriteNumberValue(number); break;
            default: throw new JsonException($"A value of type '{value.GetType()}' has no JSON form.");
        }
    }
    public static ImmutableArray<T> Array<T>(JsonElement value, Func<JsonElement, string, T> read, string path)
    {
        var builder = ImmutableArray.CreateBuilder<T>(); var index = 0;
        foreach (var element in value.EnumerateArray()) builder.Add(read(element, path + "[" + index++ + "]"));
        return builder.ToImmutable();
    }
    public static ImmutableDictionary<string, T> Dictionary<T>(JsonElement value, Func<JsonElement, string, T> read, string path)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, T>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (builder.ContainsKey(property.Name)) throw new JsonException("Duplicate dictionary key.");
            builder.Add(property.Name, read(property.Value, path + "." + property.Name));
        }
        return builder.ToImmutable();
    }
    public static void WriteArray<T>(Utf8JsonWriter writer, ImmutableArray<T> values, Action<Utf8JsonWriter, T> write)
    {
        writer.WriteStartArray();
        if (!values.IsDefault) foreach (var value in values) write(writer, value);
        writer.WriteEndArray();
    }
    public static void WriteDictionary<T>(Utf8JsonWriter writer, ImmutableDictionary<string, T> values, Action<Utf8JsonWriter, T> write)
    {
        writer.WriteStartObject();
        foreach (var pair in values) { writer.WritePropertyName(pair.Key); write(writer, pair.Value); }
        writer.WriteEndObject();
    }
}
