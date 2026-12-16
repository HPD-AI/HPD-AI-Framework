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

    public async Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.JsonTypeInfo?.Type is { } schemaType)
        {
            HPDAgentOpenApiPortableSchema.ApplyAuthenticationDiscriminator(schema, schemaType);
            if (typeof(IConfigOverrides).IsAssignableFrom(schemaType) && schemaType.GetMethod("JsonSchema", Type.EmptyTypes) is { IsStatic: true } describe
                && describe.Invoke(null, null) is JsonObject described)
            {
                CopyGeneratedSchema(schema, described);
                await ResolveWholeValuesAsync(schema, described, schemaType, context, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// A setting a run replaces as a whole is described by its own record schema, which only the exporter can produce:
    /// each property the generated schema marks <c>x-hpd-whole</c> is replaced by that record's schema (or null).
    /// </summary>
    private static async Task ResolveWholeValuesAsync(
        OpenApiSchema schema, JsonObject described, Type overridesType, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (described["properties"] is not JsonObject properties || schema.Properties is null)
            return;
        foreach (var (name, node) in properties)
        {
            if (node is not JsonObject { } member)
                continue;
            // A list of whole values (the harness overrides a descendant default carries) is described by its item's own record schema.
            if (member["items"] is JsonObject { } itemMember && itemMember["x-hpd-whole"]?.GetValue<string>() is { } itemTypeName
                && schema.Properties.TryGetValue(name, out var list) && list is OpenApiSchema listSchema)
            {
                var itemType = overridesType.Assembly.GetType(itemTypeName)
                    ?? throw new InvalidOperationException($"The list setting '{name}' names item type '{itemTypeName}', which is not in the assembly of {overridesType}.");
                listSchema.Items = await context.GetOrCreateSchemaAsync(itemType, null, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (member["x-hpd-whole"]?.GetValue<string>() is not { } typeName)
            {
                // A section of the overrides (a family of clients, a nested record) carries its own whole-value members.
                if (schema.Properties.TryGetValue(name, out var nested) && nested is OpenApiSchema nestedSchema)
                    await ResolveWholeValuesAsync(nestedSchema, member, overridesType, context, cancellationToken).ConfigureAwait(false);
                continue;
            }
            var type = overridesType.Assembly.GetType(typeName)
                ?? throw new InvalidOperationException($"The whole-value setting '{name}' names '{typeName}', which is not in the assembly of {overridesType}.");
            var resolved = await context.GetOrCreateSchemaAsync(type, null, cancellationToken).ConfigureAwait(false);
            var nullable = member["type"] is JsonArray types && types.Any(static item => item?.GetValue<string>() == "null");
            schema.Properties[name] = nullable
                ? new OpenApiSchema { AnyOf = [new OpenApiSchema { Type = JsonSchemaType.Null }, resolved] }
                : resolved;
        }
    }

    /// <summary>
    /// Copies the schema a generated overrides type describes itself with. Those types are read and written by a converter,
    /// which the default exporter cannot look inside.
    /// </summary>
    private static void CopyGeneratedSchema(OpenApiSchema target, JsonObject source)
    {
        var converted = Convert(source);
        target.Type = converted.Type;
        target.Properties = converted.Properties;
        target.AdditionalPropertiesAllowed = converted.AdditionalPropertiesAllowed;
        target.AdditionalProperties = converted.AdditionalProperties;
        target.Items = converted.Items;
        target.Enum = converted.Enum;
    }

    private static OpenApiSchema Convert(JsonObject node)
    {
        var schema = new OpenApiSchema();
        var types = node["type"] switch { JsonArray array => array.Select(static item => item?.GetValue<string>()), JsonValue value => [value.GetValue<string>()], _ => [] };
        foreach (var name in types)
            if (Enum.TryParse<JsonSchemaType>(name, ignoreCase: true, out var kind))
                schema.Type = (schema.Type ?? 0) | kind;
        if (node["properties"] is JsonObject properties)
            schema.Properties = properties.ToDictionary(static pair => pair.Key, static pair => (IOpenApiSchema)Convert(pair.Value!.AsObject()));
        if (node["items"] is JsonObject items)
            schema.Items = Convert(items);
        if (node["additionalProperties"] is JsonObject extra)
            schema.AdditionalProperties = Convert(extra);
        else if (node["additionalProperties"] is JsonValue flag && flag.TryGetValue<bool>(out var allowed))
            schema.AdditionalPropertiesAllowed = allowed;
        if (node["enum"] is JsonArray values)
            schema.Enum = values.Select(static item => item?.DeepClone()).ToList()!;
        return schema;
    }
}
