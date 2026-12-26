using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using HPD.Graph.Abstractions.Serialization;

namespace HPD.Graph.Core.Caching;

/// <summary>
/// Writes a value as text that is the same for equal values, whatever the order of a dictionary's keys or the
/// computer's language, and different for different ones: the text "1" is not the number 1.
/// </summary>
internal static class CanonicalValue
{
    internal static string Of(object? value)
    {
        var text = new StringBuilder();
        Write(text, value);
        return text.ToString();
    }

    private static void Write(StringBuilder text, object? value)
    {
        switch (value)
        {
            case null:
                text.Append("null");
                break;
            case string word:
                text.Append('"').Append(word.Length).Append(':').Append(word).Append('"');
                break;
            case bool flag:
                text.Append(flag ? "true" : "false");
                break;
            case byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
                text.Append(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture));
                break;
            case JsonElement json:
                Write(text, json);
                break;
            case IReadOnlyDictionary<string, object> pairs:
                WriteObject(text, pairs.Select(pair => (pair.Key, (object?)pair.Value)));
                break;
            case IDictionary<string, object> pairs:
                WriteObject(text, pairs.Select(pair => (pair.Key, (object?)pair.Value)));
                break;
            case IDictionary pairs when pairs.Keys.Cast<object>().All(key => key is string):
                WriteObject(text, Entries(pairs));
                break;
            case IEnumerable items:
                text.Append('[');
                foreach (var item in items)
                {
                    Write(text, item);
                    text.Append(',');
                }
                text.Append(']');
                break;
            default:
                // Dates, ids and enums, by the text they have in JSON; anything else is refused with the reason.
                Write(text, GraphJsonValue.ToJsonElement(value, "fingerprint value"));
                break;
        }
    }

    private static void Write(StringBuilder text, JsonElement json)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(text, json.EnumerateObject().Select(property => (property.Name, (object?)property.Value)));
                break;
            case JsonValueKind.Array:
                text.Append('[');
                foreach (var item in json.EnumerateArray())
                {
                    Write(text, item);
                    text.Append(',');
                }
                text.Append(']');
                break;
            case JsonValueKind.String:
                Write(text, json.GetString());
                break;
            case JsonValueKind.True or JsonValueKind.False:
                Write(text, json.GetBoolean());
                break;
            case JsonValueKind.Number:
                text.Append(json.GetRawText());
                break;
            default:
                text.Append("null");
                break;
        }
    }

    // Only a dictionary's own enumerator gives entries: as a sequence it gives pairs of its own types.
    private static IEnumerable<(string Key, object? Value)> Entries(IDictionary pairs)
    {
        foreach (DictionaryEntry entry in pairs)
            yield return ((string)entry.Key, entry.Value);
    }

    private static void WriteObject(StringBuilder text, IEnumerable<(string Key, object? Value)> pairs)
    {
        text.Append('{');
        foreach (var (key, value) in pairs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            text.Append(key.Length).Append(':').Append(key).Append('=');
            Write(text, value);
            text.Append(',');
        }
        text.Append('}');
    }
}
