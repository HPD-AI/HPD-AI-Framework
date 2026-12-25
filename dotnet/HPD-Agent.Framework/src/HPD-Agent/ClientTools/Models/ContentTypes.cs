// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.ClientTools;

/// <summary>
/// Base interface for tool result content.
/// Supports text, binary (images, files), and structured data.
/// </summary>
[JsonConverter(typeof(ToolResultContentJsonConverter))]
public interface IToolResultContent
{
    /// <summary>
    /// The content type discriminator.
    /// </summary>
    string Type { get; }
}

/// <summary>
/// Plain text content.
/// </summary>
public record TextContent(string Text) : IToolResultContent
{
    /// <inheritdoc />
    public string Type => "text";
}

/// <summary>
/// Binary content (images, PDFs, files, etc).
/// At least one of Data, Url, or Id must be provided.
/// </summary>
/// <param name="MimeType">MIME type (e.g., "image/png", "application/pdf")</param>
/// <param name="Data">Base64-encoded binary data</param>
/// <param name="Url">URL to fetch the content from</param>
/// <param name="Id">Reference ID for content stored elsewhere</param>
/// <param name="Filename">Optional filename for downloads</param>
public record BinaryContent(
    string MimeType,
    string? Data = null,
    string? Url = null,
    string? Id = null,
    string? Filename = null
) : IToolResultContent
{
    /// <inheritdoc />
    public string Type => "binary";

    /// <summary>For stored media of a tool result: how many the tool asks to have kept in the model's requests.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? KeepNewest { get; init; }

    /// <summary>
    /// Validates the binary content.
    /// </summary>
    /// <exception cref="ArgumentException">If no data source is provided</exception>
    public void Validate()
    {
        if (string.IsNullOrEmpty(MimeType))
            throw new ArgumentException("MimeType is required", nameof(MimeType));

        if (string.IsNullOrEmpty(Data) && string.IsNullOrEmpty(Url) && string.IsNullOrEmpty(Id))
            throw new ArgumentException("BinaryContent requires at least one of Data, Url, or Id");
    }
}

/// <summary>
/// Structured JSON content for complex data.
/// Useful when the result needs to be parsed programmatically.
/// </summary>
public record JsonContent(JsonElement Value) : IToolResultContent
{
    /// <inheritdoc />
    public string Type => "json";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TextContent))]
[JsonSerializable(typeof(BinaryContent))]
[JsonSerializable(typeof(JsonContent))]
internal partial class ToolResultContentJsonContext : JsonSerializerContext
{
}

/// <summary>
/// JSON converter for tool result content payloads.
/// </summary>
public sealed class ToolResultContentJsonConverter : JsonConverter<IToolResultContent>
{
    /// <inheritdoc />
    public override IToolResultContent? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        if (!root.TryGetProperty("type", out var typeElement))
        {
            throw new JsonException("Tool result content must include a 'type' discriminator.");
        }

        var type = typeElement.GetString();

        return type switch
        {
            "text" => root.Deserialize(ToolResultContentJsonContext.Default.TextContent),
            "binary" => root.Deserialize(ToolResultContentJsonContext.Default.BinaryContent),
            "json" => root.Deserialize(ToolResultContentJsonContext.Default.JsonContent),
            _ => throw new JsonException($"Unsupported tool result content type '{type}'.")
        };
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, IToolResultContent value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case TextContent text:
                JsonSerializer.Serialize(writer, text, ToolResultContentJsonContext.Default.TextContent);
                return;
            case BinaryContent binary:
                JsonSerializer.Serialize(writer, binary, ToolResultContentJsonContext.Default.BinaryContent);
                return;
            case JsonContent json:
                JsonSerializer.Serialize(writer, json, ToolResultContentJsonContext.Default.JsonContent);
                return;
            default:
                throw new JsonException($"Unsupported tool result content runtime type '{value.GetType().FullName}'.");
        }
    }
}
