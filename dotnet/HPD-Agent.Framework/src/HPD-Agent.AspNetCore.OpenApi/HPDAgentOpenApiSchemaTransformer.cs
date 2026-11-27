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

    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.JsonTypeInfo?.Type is { } schemaType)
        {
            HPDAgentOpenApiPortableSchema.ApplyAuthenticationDiscriminator(schema, schemaType);
            if (schemaType == typeof(AgentInvocationMode))
            {
                schema.Type = JsonSchemaType.String;
                schema.Enum = [JsonValue.Create("synchronous"), JsonValue.Create("background")];
            }
        }

        var property = context.JsonPropertyInfo;
        if (property is null)
            return Task.CompletedTask;

        var isNullableValueType = Nullable.GetUnderlyingType(property.PropertyType) is not null;
        var isNullableReferenceType = !property.PropertyType.IsValueType &&
            (property.IsGetNullable || property.IsSetNullable);
        if (!isNullableValueType && !isNullableReferenceType)
            return Task.CompletedTask;

        if (schema.Type is { } type)
            schema.Type = type | JsonSchemaType.Null;
        else if (property.PropertyType == typeof(JsonElement?))
            NullableAnyJson.AddOrUpdate(schema, true);
        return Task.CompletedTask;
    }
}
