using System.Collections.Immutable;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>
/// Reference to a toolharness in config. Supports JSON shorthand (string) or full object.
/// </summary>
/// <remarks>
/// <para>
/// A reference names its harness by the exact activation identity the source generator gives it
/// (<c>Assembly:Namespace:ClassName</c>), as <c>runtime.Composition.ToolHarnesses</c> lists it. Definitions are checked
/// against the runtime's composition when they are registered or saved.
/// </para>
/// <para>
/// ToolHarnessReference enables flexible JSON configuration syntax:
/// </para>
/// <para>
/// <b>Simple syntax (just name):</b>
/// <code>
/// { "toolHarnesses": ["MyApp:MyApp.Tools:MathToolHarness", "MyApp:MyApp.Tools:SearchToolHarness"] }
/// </code>
/// </para>
/// <para>
/// <b>Rich syntax (with configuration):</b>
/// <code>
/// {
///   "toolHarnesses": [
///     "MyApp:MyApp.Tools:MathToolHarness",
///     { "name": "MyApp:MyApp.Tools:FileToolHarness", "functions": ["ReadFile", "WriteFile"] },
///     { "name": "MyApp:MyApp.Tools:ApiToolHarness", "config": { "apiKey": "${API_KEY}" } },
///     { "name": "MyApp:MyApp.Tools:SearchToolHarness", "metadata": { "providerName": "Tavily" } }
///   ]
/// }
/// </code>
/// </para>
/// </remarks>
[JsonConverter(typeof(ToolHarnessReferenceConverter))]
public sealed record ToolHarnessReference
{
    internal string? SourcePath { get; init; }
    internal IReadOnlyDictionary<string, HPD.Serialization.HpdConfigSourceLocation>? SourceLocations { get; init; }

    /// <summary>
    /// The harness's exact generated activation identity (<c>Assembly:Namespace:ClassName</c>), matched ordinally.
    /// </summary>
    public string Name { get; init; } = "";

    /// <summary>
    /// Specific functions to include from this toolharness.
    /// Null = include all functions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use this for selective function registration when you want to expose
    /// only a subset of a toolharness's functions to the LLM.
    /// </para>
    /// <para>
    /// <b>Example:</b>
    /// <code>
    /// { "name": "MyApp:MyApp.Tools:FileToolHarness", "functions": ["ReadFile", "ListFiles"] }
    /// </code>
    /// This exposes only ReadFile and ListFiles, hiding WriteFile and DeleteFile.
    /// </para>
    /// </remarks>
    public ImmutableArray<string>? Functions { get; init; }

    /// <summary>
    /// ToolHarness-specific configuration (constructor parameters, API keys, etc.).
    /// Deserialized using the toolharness's registered config type.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The source generator binds this payload through the owner's
    /// <c>IConfig&lt;T&gt;</c> construction contract.
    /// </para>
    /// <para>
    /// <b>Example:</b>
    /// <code>
    /// { "name": "MyApp:MyApp.Tools:SearchToolHarness", "config": { "apiKey": "${SEARCH_API_KEY}", "maxResults": 10 } }
    /// </code>
    /// </para>
    /// </remarks>
    public JsonElement? Config { get; init; }

    /// <summary>
    /// ToolHarness metadata for dynamic descriptions and conditional functions.
    /// Deserialized to the toolharness's IToolMetadata type from [AIFunction&lt;TMetadata&gt;].
    /// </summary>
    /// <remarks>
    /// <para>
    /// Metadata enables runtime configuration of:
    /// - Dynamic descriptions: [AIDescription("Search using {metadata.DefaultProvider}")]
    /// - Conditional functions: [ConditionalFunction("HasTavilyProvider")]
    /// </para>
    /// <para>
    /// <b>Example:</b>
    /// <code>
    /// {
    ///   "name": "MyApp:MyApp.Tools:SearchToolHarness",
    ///   "metadata": {
    ///     "hasTavilyProvider": true,
    ///     "defaultProvider": "tavily"
    ///   }
    /// }
    /// </code>
    /// </para>
    /// </remarks>
    public JsonElement? Metadata { get; init; }

    /// <summary>
    /// Gets or sets a code-supplied harness instance used instead of activating the harness from
    /// <see cref="Config"/>. Its functions are created through the harness's generated registration.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public object? Instance { get; init; }

    /// <summary>
    /// Gets or sets a code-supplied metadata object for dynamic descriptions and conditional functions,
    /// used when the metadata has no JSON contract and so cannot be written to <see cref="Metadata"/>.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public IToolMetadata? Context { get; init; }

    /// <summary>Gets or sets borrowed dependencies supplied to this harness's generated activation.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public IReadOnlyDictionary<Type, object>? Dependencies { get; init; }

    /// <summary>
    /// Gets or sets exact-type activation overrides for middleware this harness declares, keyed by the
    /// declared middleware type.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public IReadOnlyDictionary<Type, ToolHarnessMiddlewareFactory>? MiddlewareOverrides { get; init; }

    /// <summary>
    /// Gets or sets selectors of managed skills this harness loads from the runtime's content-backed skill
    /// store. Each selector is one attachment; a selector with no filter loads every stored skill.
    /// </summary>
    /// <remarks>
    /// <code>
    /// { "name": "MyApp:MyApp.Tools:SupportHarness", "storedSkills": [ { "idPrefix": "support." }, { "tags": { "team": "billing" } } ] }
    /// </code>
    /// </remarks>
    public ImmutableArray<SkillQuery>? StoredSkills { get; init; }

    /// <summary>Gets or sets code-supplied runtime skill sources owned by this harness.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public IReadOnlyList<ISkillSource>? SkillSources { get; init; }

    /// <summary>
    /// Gets or sets managed skills this harness loads from explicit content-backed skill stores supplied in code.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public IReadOnlyList<ToolHarnessSkillStoreSource>? SkillStores { get; init; }

    /// <summary>
    /// Implicit conversion from string for simple syntax support.
    /// </summary>
    /// <param name="name">The harness's exact activation identity.</param>
    public static implicit operator ToolHarnessReference(string name) => new() { Name = name };

    /// <summary>
    /// Returns the harness identity for debugging.
    /// </summary>
    public override string ToString() => Name;
}

/// <summary>
/// JSON converter that supports both string and object syntax for ToolHarnessReference.
/// </summary>
/// <remarks>
/// <para>
/// Enables polymorphic JSON deserialization:
/// - String value: "MyApp:MyApp.Tools:MathToolHarness" -> ToolHarnessReference { Name = "MyApp:MyApp.Tools:MathToolHarness" }
/// - Object value: { "name": "...", "config": {...} } -> Full ToolHarnessReference
/// </para>
/// </remarks>
public class ToolHarnessReferenceConverter : JsonConverter<ToolHarnessReference>
{
    /// <summary>
    /// Reads a ToolHarnessReference from JSON.
    /// </summary>
    public override ToolHarnessReference? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            // Simple syntax: "MyApp:MyApp.Tools:MathToolHarness"
            var name = reader.GetString();
            return new ToolHarnessReference { Name = name ?? "" };
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            // Rich syntax: { "name": "...", ... }
            var reference = new ToolHarnessReference();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;

                var propertyName = reader.GetString();
                if (!seen.Add(propertyName!)) throw new JsonException("Duplicate harness reference property.");
                reader.Read();

                switch (propertyName)
                {
                    case "name":
                        reference = reference with { Name = reader.GetString() ?? "" };
                        break;
                    case "functions":
                        reference = reference with { Functions = [.. ReadStringList(ref reader)] };
                        break;
                    case "config":
                        reference = reference with { Config = JsonElement.ParseValue(ref reader) };
                        break;
                    case "metadata":
                        reference = reference with { Metadata = JsonElement.ParseValue(ref reader) };
                        break;
                    case "storedSkills":
                        reference = reference with { StoredSkills = [.. ReadSkillQueries(ref reader)] };
                        break;
                    default:
                        throw new JsonException($"Unknown harness reference property '{propertyName}'.");
                }
            }

            return reference;
        }

        throw new JsonException($"Unexpected token type {reader.TokenType} when reading ToolHarnessReference");
    }

    /// <summary>
    /// Writes a ToolHarnessReference to JSON.
    /// Uses simple syntax when only name is set, object syntax otherwise.
    /// </summary>
    public override void Write(Utf8JsonWriter writer, ToolHarnessReference value, JsonSerializerOptions options)
    {
        // Use simple syntax if only name is set
        if (value.Functions == null && !value.Config.HasValue && !value.Metadata.HasValue && value.StoredSkills == null)
        {
            writer.WriteStringValue(value.Name);
            return;
        }

        // Use object syntax for rich configuration
        writer.WriteStartObject();
        writer.WriteString("name", value.Name);

        if (value.Functions != null)
        {
            writer.WritePropertyName("functions");
            WriteStringList(writer, value.Functions);
        }

        if (value.Config.HasValue)
        {
            writer.WritePropertyName("config");
            value.Config.Value.WriteTo(writer);
        }

        if (value.Metadata.HasValue)
        {
            writer.WritePropertyName("metadata");
            value.Metadata.Value.WriteTo(writer);
        }

        if (value.StoredSkills != null)
        {
            writer.WritePropertyName("storedSkills");
            writer.WriteStartArray();
            foreach (var query in value.StoredSkills)
                WriteSkillQuery(writer, query);
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static List<string> ReadStringList(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Expected an array of function names.");

        var values = new List<string>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
                return values;

            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException("Function names must be strings.");

            values.Add(reader.GetString() ?? string.Empty);
        }

        throw new JsonException("Unexpected end of JSON while reading function names.");
    }

    private static List<SkillQuery> ReadSkillQueries(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Expected an array of stored-skill selectors.");
        var queries = new List<SkillQuery>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
                return queries;
            queries.Add(ReadSkillQuery(ref reader));
        }
        throw new JsonException("Unexpected end of JSON while reading stored-skill selectors.");
    }

    private static SkillQuery ReadSkillQuery(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("A stored-skill selector must be an object.");
        string? idPrefix = null;
        HashSet<string>? ids = null;
        Dictionary<string, string>? tags = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return new SkillQuery(idPrefix, ids, tags);
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected a stored-skill selector property.");
            var name = reader.GetString()!;
            if (!seen.Add(name)) throw new JsonException("Duplicate stored-skill selector property.");
            reader.Read();
            switch (name)
            {
                case "idPrefix":
                    idPrefix = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                    break;
                case "ids":
                    ids = reader.TokenType == JsonTokenType.Null
                        ? null
                        : ReadStringList(ref reader).ToHashSet(StringComparer.Ordinal);
                    break;
                case "tags":
                    tags = reader.TokenType == JsonTokenType.Null ? null : ReadStringMap(ref reader);
                    break;
                default:
                    throw new JsonException($"Unknown stored-skill selector property '{name}'.");
            }
        }
        throw new JsonException("Unexpected end of JSON while reading a stored-skill selector.");
    }

    private static Dictionary<string, string> ReadStringMap(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected an object of string tags.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return values;
            var key = reader.GetString()!;
            reader.Read();
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException("Tag values must be strings.");
            if (!values.TryAdd(key, reader.GetString()!))
                throw new JsonException($"Duplicate tag '{key}'.");
        }
        throw new JsonException("Unexpected end of JSON while reading tags.");
    }

    private static void WriteSkillQuery(Utf8JsonWriter writer, SkillQuery query)
    {
        writer.WriteStartObject();
        if (query.IdPrefix is not null)
            writer.WriteString("idPrefix", query.IdPrefix);
        if (query.Ids is not null)
        {
            writer.WritePropertyName("ids");
            WriteStringList(writer, query.Ids.Order(StringComparer.Ordinal));
        }
        if (query.Tags is not null)
        {
            writer.WritePropertyName("tags");
            writer.WriteStartObject();
            foreach (var tag in query.Tags.OrderBy(static tag => tag.Key, StringComparer.Ordinal))
                writer.WriteString(tag.Key, tag.Value);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static void WriteStringList(Utf8JsonWriter writer, IEnumerable<string> values)
    {
        writer.WriteStartArray();
        foreach (var value in values)
            writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

}

/// <summary>Managed skills a harness loads from one explicit content-backed skill store supplied in code.</summary>
/// <param name="Store">The store the skills are read from.</param>
/// <param name="Query">Which stored skills the harness loads.</param>
public sealed record ToolHarnessSkillStoreSource(IContentBackedSkillStore Store, SkillQuery Query);
