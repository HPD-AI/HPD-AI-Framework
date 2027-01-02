// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Storage;

/// <summary>How a store that keeps text writes the records, without reflection.</summary>
internal static class EvaluationRecordJson
{
    internal static EvaluationRecordJsonContext Context { get; } = new(CreateOptions());

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };
        options.TypeInfoResolverChain.Add(new EvaluationRecordJsonContext());
        // What tools were given and answered is in the messages.
        foreach (var resolver in HpdAgentJsonUtilities.DefaultOptions.TypeInfoResolverChain)
            options.TypeInfoResolverChain.Add(resolver);
        HpdAgentJsonUtilities.RegisterContentTypes(options);
        return options;
    }
}

[JsonSerializable(typeof(EvaluationRunRecord))]
[JsonSerializable(typeof(EvaluationCheckRecord))]
[JsonSerializable(typeof(EvaluationMetric))]
[JsonSerializable(typeof(NumericMetric))]
[JsonSerializable(typeof(BooleanMetric))]
[JsonSerializable(typeof(StringMetric))]
internal sealed partial class EvaluationRecordJsonContext : JsonSerializerContext;

/// <summary>
/// Values of any kind that an application gave a turn. Numbers, texts, lists and maps are kept; anything else is kept as its text, since storing
/// a run must not fail for what somebody noted beside it. They come back as <see cref="JsonElement"/>.
/// </summary>
internal sealed class NotedValuesConverter : JsonConverter<IReadOnlyDictionary<string, object>>
{
    public override IReadOnlyDictionary<string, object>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        using var document = JsonDocument.ParseValue(ref reader);
        return document.RootElement.EnumerateObject().ToDictionary(static pair => pair.Name, static pair => (object)pair.Value.Clone(), StringComparer.Ordinal);
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, object> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (name, one) in value)
        {
            writer.WritePropertyName(name);
            Write(writer, one);
        }
        writer.WriteEndObject();
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case string text: writer.WriteStringValue(text); break;
            case bool yes: writer.WriteBooleanValue(yes); break;
            case byte or sbyte or short or ushort or int or uint or long: writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            case ulong number: writer.WriteNumberValue(number); break;
            case decimal number: writer.WriteNumberValue(number); break;
            case float or double when Convert.ToDouble(value, CultureInfo.InvariantCulture) is var number && double.IsFinite(number): writer.WriteNumberValue(number); break;
            case JsonElement { ValueKind: JsonValueKind.Undefined }: writer.WriteNullValue(); break;
            case JsonElement json: json.WriteTo(writer); break;
            case IDictionary map:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in map)
                {
                    writer.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "");
                    Write(writer, entry.Value);
                }
                writer.WriteEndObject();
                break;
            case IEnumerable list:
                writer.WriteStartArray();
                foreach (var item in list) Write(writer, item);
                writer.WriteEndArray();
                break;
            default: writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
        }
    }
}
