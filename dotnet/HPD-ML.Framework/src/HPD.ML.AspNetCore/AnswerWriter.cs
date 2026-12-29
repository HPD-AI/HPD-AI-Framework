namespace HPD.ML.AspNetCore;

using System.Collections;
using System.Text.Json;
using HPD.ML.Abstractions;

/// <summary>Writes the rows of an answer as JSON. A number that JSON cannot hold, such as NaN, is written as null.</summary>
internal static class AnswerWriter
{
    public static void Rows(Utf8JsonWriter json, IDataHandle rows)
    {
        var columns = rows.Schema.Columns;
        json.WriteStartArray("rows");
        using var cursor = rows.GetCursor(columns.Select(c => c.Name));
        while (cursor.MoveNext())
        {
            json.WriteStartObject();
            foreach (var column in columns)
            {
                json.WritePropertyName(column.Name);
                Value(json, cursor.Current.GetValue<object>(column.Name));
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
            case double n when double.IsFinite(n): json.WriteNumberValue(n); break;
            case float or double: json.WriteNullValue(); break;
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
