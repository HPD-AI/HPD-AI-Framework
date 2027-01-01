using System.Text.Json;

namespace HPD.Agent.ToolHarness.Browser.Vocabulary;

/// <summary>
/// Fills in the parameters of a step. <c>"$x"</c> is replaced by the value of x, whatever its kind; <c>"$x?"</c> is left out with its
/// name when there is none; an object whose name ends in <c>?</c> is left out when one of the values in it is missing.
/// </summary>
internal static class StepTemplate
{
    /// <param name="values">Texts, whole and other numbers, truth values, JSON, or lists of texts.</param>
    public static byte[] Fill(string template, IReadOnlyDictionary<string, object?> values)
    {
        using var parsed = JsonDocument.Parse(template);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) Write(writer, parsed.RootElement, values);
        return stream.ToArray();
    }

    /// <summary>The names a template needs: those without a question mark, here or around them.</summary>
    public static IEnumerable<string> Needs(string template)
    {
        using var parsed = JsonDocument.Parse(template);
        return Names(parsed.RootElement).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> Names(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().Where(p => !p.Name.EndsWith('?')).SelectMany(p => Names(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().SelectMany(Names),
        JsonValueKind.String when e.GetString() is ['$', .. var name] && !name.EndsWith('?') => [name],
        _ => [],
    };

    private static void Write(Utf8JsonWriter writer, JsonElement e, IReadOnlyDictionary<string, object?> values)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is ['$', .. var optional, '?'] && !values.ContainsKey(optional)) continue;
                    if (p.Name.EndsWith('?') && Names(p.Value).Any(n => !values.ContainsKey(n))) continue;
                    writer.WritePropertyName(p.Name.TrimEnd('?'));
                    Write(writer, p.Value, values);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in e.EnumerateArray()) Write(writer, item, values);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String when e.GetString() is ['$', .. var name]:
                name = name.TrimEnd('?');
                Value(writer, name, values.TryGetValue(name, out var value) ? value : throw new KeyNotFoundException($"The step needs a value for '{name}'."));
                break;
            default: e.WriteTo(writer); break;
        }
    }

    private static void Value(Utf8JsonWriter writer, string name, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case string s: writer.WriteStringValue(s); break;
            case char c: writer.WriteStringValue([c]); break;
            case bool b: writer.WriteBooleanValue(b); break;
            case int i: writer.WriteNumberValue(i); break;
            case long l: writer.WriteNumberValue(l); break;
            case double d: writer.WriteNumberValue(d); break;
            case JsonElement json: json.WriteTo(writer); break;
            case IEnumerable<string> list:
                writer.WriteStartArray();
                foreach (var item in list) writer.WriteStringValue(item);
                writer.WriteEndArray();
                break;
            default: throw new ArgumentException($"'{name}' is a {value.GetType()}, which a step cannot send.");
        }
    }
}
