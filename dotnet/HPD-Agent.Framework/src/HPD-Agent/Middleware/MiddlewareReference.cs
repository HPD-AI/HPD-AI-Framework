using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>
/// Reference to a middleware in config. Supports JSON shorthand (string) or full object.
/// </summary>
/// <remarks>
/// Every configured reference is required. The agent build fails when a name cannot be
/// found in the generated registry, its dependencies cannot be resolved, or its
/// constructor throws.
/// <para>
/// MiddlewareReference enables flexible JSON configuration syntax:
/// </para>
/// <para>
/// <b>Simple syntax (just name):</b>
/// <code>
/// { "middlewares": ["LoggingMiddleware", "RetryMiddleware"] }
/// </code>
/// </para>
/// <para>
/// <b>Rich syntax (with configuration):</b>
/// <code>
/// {
///   "middlewares": [
///     "LoggingMiddleware",
///     { "name": "RateLimitMiddleware", "config": { "requestsPerMinute": 60 } }
///   ]
/// }
/// </code>
/// </para>
/// </remarks>
[JsonConverter(typeof(MiddlewareReferenceConverter))]
public sealed record MiddlewareReference
{
    /// <summary>
    /// Name of the middleware (class name or [Middleware(Name = "...")]).
    /// This is the lookup key in the source-generated middleware registry.
    /// </summary>
    public string Name { get; init; } = "";

    /// <summary>
    /// Middleware-specific configuration.
    /// Deserialized using the middleware's registered config type.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The source generator detects the explicitly marked settings parameter
    /// and stores the settings type. At resolution time, this JsonElement is
    /// deserialized to that type and passed to the constructor.
    /// </para>
    /// <para>
    /// <b>Example:</b>
    /// <code>
    /// { "name": "RateLimitMiddleware", "config": { "requestsPerMinute": 60, "burstLimit": 10 } }
    /// </code>
    /// </para>
    /// </remarks>
    public JsonElement? Config { get; init; }

    /// <summary>
    /// Implicit conversion from string for simple syntax support.
    /// </summary>
    /// <param name="name">The middleware name.</param>
    public static implicit operator MiddlewareReference(string name) => new() { Name = name };

    /// <summary>
    /// Returns the middleware name for debugging.
    /// </summary>
    public override string ToString() => Name;
}

/// <summary>
/// JSON converter that supports both string and object syntax for MiddlewareReference.
/// </summary>
/// <remarks>
/// <para>
/// Enables polymorphic JSON deserialization:
/// - String value: "LoggingMiddleware" -> MiddlewareReference { Name = "LoggingMiddleware" }
/// - Object value: { "name": "...", "config": {...} } -> Full MiddlewareReference
/// </para>
/// </remarks>
public class MiddlewareReferenceConverter : JsonConverter<MiddlewareReference>
{
    /// <summary>
    /// Reads a MiddlewareReference from JSON.
    /// </summary>
    public override MiddlewareReference? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            // Simple syntax: "LoggingMiddleware"
            var name = reader.GetString();
            return new MiddlewareReference { Name = name ?? "" };
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            // Rich syntax: { "name": "...", "config": {...} }
            var reference = new MiddlewareReference();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;

                var propertyName = reader.GetString()!;
                if (!seen.Add(propertyName))
                    throw new JsonException($"Duplicate middleware reference property '{propertyName}'.");
                reader.Read();

                switch (propertyName)
                {
                    case "name":
                        reference = reference with { Name = reader.GetString() ?? "" };
                        break;
                    case "config":
                        reference = reference with { Config = JsonElement.ParseValue(ref reader) };
                        break;
                    default:
                        throw new JsonException($"Unknown middleware reference property '{propertyName}'.");
                }
            }

            return reference;
        }

        throw new JsonException($"Unexpected token type {reader.TokenType} when reading MiddlewareReference");
    }

    /// <summary>
    /// Writes a MiddlewareReference to JSON.
    /// Uses simple syntax when only name is set, object syntax otherwise.
    /// </summary>
    public override void Write(Utf8JsonWriter writer, MiddlewareReference value, JsonSerializerOptions options)
    {
        // Use simple syntax if only name is set
        if (!value.Config.HasValue)
        {
            writer.WriteStringValue(value.Name);
            return;
        }

        // Use object syntax for rich configuration
        writer.WriteStartObject();
        writer.WriteString("name", value.Name);

        if (value.Config.HasValue)
        {
            writer.WritePropertyName("config");
            value.Config.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }
}
