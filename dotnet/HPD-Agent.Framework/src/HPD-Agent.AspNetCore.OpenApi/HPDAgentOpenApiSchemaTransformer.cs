using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace HPD.Agent.AspNetCore.OpenApi;

/// <summary>
/// Preserves nullable reference metadata that the default schema transformer
/// can omit for required properties such as a thread's optional active execution.
/// </summary>
internal sealed class HPDAgentOpenApiSchemaTransformer : IOpenApiSchemaTransformer
{
    // A JsonElement? exports as an unconstrained schema with no type to widen, so the
    // nullable flag cannot be recorded on the schema itself. Remember the instance
    // so later passes can tell it apart from a JsonElement that is always written.
    private static readonly ConditionalWeakTable<OpenApiSchema, object> NullableAnyJson = new();

    internal static bool IsNullableAnyJson(OpenApiSchema? schema) =>
        schema is not null && NullableAnyJson.TryGetValue(schema, out _);

    // An [AgentConfig] / [SettingsValue] record is read and written by its own strict converter, which the default exporter cannot look
    // inside. Each one registers here with the description its generated table produces (no reflection); a later setting adds one line.
    private static readonly IReadOnlyDictionary<Type, Func<SettingsDescription>> SettingsTypes = new Dictionary<Type, Func<SettingsDescription>>
    {
        [typeof(ToolOutputSettings)] = static () => HPD.Agent.Settings.Describe<ToolOutputSettings>(),
        [typeof(ContentRetrievalLimits)] = static () => HPD.Agent.Settings.DescribeValue<ContentRetrievalLimits>(),
        [typeof(CompactionSettings)] = static () => HPD.Agent.Settings.Describe<CompactionSettings>(),
        [typeof(CollapsingSettings)] = static () => HPD.Agent.Settings.Describe<CollapsingSettings>(),
        [typeof(VoiceSettings)] = static () => HPD.Agent.Settings.Describe<VoiceSettings>(),
    };

    public async Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.JsonTypeInfo?.Type is { } schemaType)
        {
            HPDAgentOpenApiPortableSchema.ApplyAuthenticationDiscriminator(schema, schemaType);
            if (SettingsTypes.TryGetValue(schemaType, out var describe))
            {
                var described = describe();
                CopyDescribedSchema(schema, described.Schema);
                await ResolveWholeValuesAsync(schema, described, context, cancellationToken).ConfigureAwait(false);
            }
            if (schemaType == typeof(AgentInvocationMode))
            {
                schema.Type = JsonSchemaType.String;
                schema.Enum = [JsonValue.Create("synchronous"), JsonValue.Create("background")];
            }
        }

        var property = context.JsonPropertyInfo;
        if (property is null)
            return;

        var isNullableValueType = Nullable.GetUnderlyingType(property.PropertyType) is not null;
        var isNullableReferenceType = !property.PropertyType.IsValueType &&
            (property.IsGetNullable || property.IsSetNullable);
        if (!isNullableValueType && !isNullableReferenceType)
            return;

        if (schema.Type is { } type)
            schema.Type = type | JsonSchemaType.Null;
        else if (property.PropertyType == typeof(JsonElement?))
            NullableAnyJson.AddOrUpdate(schema, true);
    }

    /// <summary>Each member holding a whole-value record is described by that record's own (named) schema, or by it or null when nullable.</summary>
    private static async Task ResolveWholeValuesAsync(
        OpenApiSchema schema, SettingsDescription described, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (schema.Properties is null)
            return;
        foreach (var (name, type) in described.WholeValues)
        {
            var resolved = await context.GetOrCreateSchemaAsync(type, null, cancellationToken).ConfigureAwait(false);
            var nullable = described.Schema["properties"]?[name]?["type"] is JsonArray types && types.Any(static item => item?.GetValue<string>() == "null");
            if (nullable)
            {
                var wrapper = new OpenApiSchema { AnyOf = [new OpenApiSchema { Type = JsonSchemaType.Null }, resolved] };
                // The run flags describe the member, so they stay on the wrapper the member is now described by.
                foreach (var (key, value) in described.Schema["properties"]![name]!.AsObject())
                    if (key.StartsWith("x-", StringComparison.Ordinal) && value is not null)
                        (wrapper.Extensions ??= new Dictionary<string, IOpenApiExtension>())[key] = new JsonNodeExtension(value.DeepClone());
                schema.Properties[name] = wrapper;
            }
            else
                schema.Properties[name] = resolved;
        }
    }

    private static void CopyDescribedSchema(OpenApiSchema target, JsonObject source)
    {
        var converted = Convert(source);
        target.Type = converted.Type;
        target.Properties = converted.Properties;
        target.AdditionalPropertiesAllowed = converted.AdditionalPropertiesAllowed;
        target.AdditionalProperties = converted.AdditionalProperties;
    }

    private static OpenApiSchema Convert(JsonObject node)
    {
        var schema = new OpenApiSchema();
        var types = node["type"] switch { JsonArray array => array.Select(static item => item?.GetValue<string>()), JsonValue value => [value.GetValue<string>()], _ => [] };
        foreach (var name in types)
            if (Enum.TryParse<JsonSchemaType>(name, ignoreCase: true, out var kind))
                schema.Type = (schema.Type ?? 0) | kind;
        if (node["format"] is JsonValue format && format.TryGetValue<string>(out var text))
            schema.Format = text;
        if (node["properties"] is JsonObject properties)
            schema.Properties = properties.ToDictionary(static pair => pair.Key, static pair => (IOpenApiSchema)Convert(pair.Value!.AsObject()));
        if (node["items"] is JsonObject items)
            schema.Items = Convert(items);
        if (node["additionalProperties"] is JsonValue flag && flag.TryGetValue<bool>(out var allowed))
            schema.AdditionalPropertiesAllowed = allowed;
        else if (node["additionalProperties"] is JsonObject valueSchema)
            schema.AdditionalProperties = Convert(valueSchema);
        if (node["enum"] is JsonArray values)
            schema.Enum = values.Select(static item => item?.DeepClone()).ToList()!;
        foreach (var (key, value) in node)
            if (key.StartsWith("x-", StringComparison.Ordinal) && value is not null)
            {
                schema.Extensions ??= new Dictionary<string, IOpenApiExtension>();
                schema.Extensions[key] = new JsonNodeExtension(value.DeepClone());
            }
        return schema;
    }
}
