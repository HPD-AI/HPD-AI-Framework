namespace HPD.ML.AspNetCore;

using System.Collections;
using System.Globalization;
using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Writes the rows of an answer as JSON. A number that JSON cannot hold, such as NaN, is written as null.</summary>
internal static class AnswerWriter
{
    public static void Rows(Utf8JsonWriter json, IDataHandle rows)
    {
        var columns = rows.Schema.Fields;
        json.WriteStartArray("rows");
        foreach (var batch in rows.Batches())
            using (batch)
                for (int row = 0; row < batch.Rows; row++)
                {
                    json.WriteStartObject();
                    for (int c = 0; c < columns.Count; c++)
                    {
                        json.WritePropertyName(columns[c].Name);
                        Value(json, batch[c].GetValue(row));
                    }

                    json.WriteEndObject();
                }

        json.WriteEndArray();
    }

    private static void Value(Utf8JsonWriter json, object? value)
    {
        switch (value)
        {
            case null: json.WriteNullValue(); break;
            case string text: json.WriteStringValue(text); break;
            case bool yes: json.WriteBooleanValue(yes); break;
            case float n when float.IsFinite(n): json.WriteNumberValue(n); break;
            case Half n when Half.IsFinite(n): json.WriteNumberValue((float)n); break;
            case double n when double.IsFinite(n): json.WriteNumberValue(n); break;
            case float or double or Half: json.WriteNullValue(); break;
            case decimal n: json.WriteNumberValue(n); break;
            case int n: json.WriteNumberValue(n); break;
            case long n: json.WriteNumberValue(n); break;
            case uint n: json.WriteNumberValue(n); break;
            case ulong n: json.WriteNumberValue(n); break;
            case short n: json.WriteNumberValue(n); break;
            case ushort n: json.WriteNumberValue(n); break;
            case byte n: json.WriteNumberValue(n); break;
            case sbyte n: json.WriteNumberValue(n); break;
            case DateTime time: json.WriteStringValue(time); break;
            case DateTimeOffset time: json.WriteStringValue(time); break;
            case DateOnly or TimeOnly: json.WriteStringValue(string.Create(CultureInfo.InvariantCulture, $"{value:O}")); break;
            case Guid id: json.WriteStringValue(id); break;
            case IEnumerable list:
                json.WriteStartArray();
                foreach (var each in list)
                    Value(json, each);
                json.WriteEndArray();
                break;
            default:
                throw new InvalidOperationException($"A {value.GetType().Name} cannot be written as JSON.");
        }
    }
}
