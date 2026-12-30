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
        [typeof(ToolInputSettings)] = static () => HPD.Agent.Settings.Describe<ToolInputSettings>(),
        [typeof(ToolOutputSettings)] = static () => HPD.Agent.Settings.Describe<ToolOutputSettings>(),
        [typeof(ContentRetrievalLimits)] = static () => HPD.Agent.Settings.DescribeValue<ContentRetrievalLimits>(),
        [typeof(CompactionSettings)] = static () => HPD.Agent.Settings.Describe<CompactionSettings>(),
        [typeof(CollapsingSettings)] = static () => HPD.Agent.Settings.Describe<CollapsingSettings>(),
        [typeof(VoiceSettings)] = static () => HPD.Agent.Settings.Describe<VoiceSettings>(),
        [typeof(ClientsSettings)] = static () => HPD.Agent.Settings.Describe<ClientsSettings>(),
        [typeof(ChatClientSettings)] = static () => HPD.Agent.Settings.Describe<ChatClientSettings>(),
        [typeof(TextToSpeechClientSettings)] = static () => HPD.Agent.Settings.Describe<TextToSpeechClientSettings>(),
        [typeof(SpeechToTextClientSettings)] = static () => HPD.Agent.Settings.Describe<SpeechToTextClientSettings>(),
        [typeof(RealtimeClientSettings)] = static () => HPD.Agent.Settings.Describe<RealtimeClientSettings>(),
        [typeof(ImageGenerationClientSettings)] = static () => HPD.Agent.Settings.Describe<ImageGenerationClientSettings>(),
        [typeof(EmbeddingsClientSettings)] = static () => HPD.Agent.Settings.Describe<EmbeddingsClientSettings>(),
        [typeof(HostedFilesClientSettings)] = static () => HPD.Agent.Settings.Describe<HostedFilesClientSettings>(),
        [typeof(VoiceActivityClientSettings)] = static () => HPD.Agent.Settings.Describe<VoiceActivityClientSettings>(),
        [typeof(EndOfTurnClientSettings)] = static () => HPD.Agent.Settings.Describe<EndOfTurnClientSettings>(),
        [typeof(DecisionClientSettings)] = static () => HPD.Agent.Settings.Describe<DecisionClientSettings>(),
        [typeof(ModelCatalogClientSettings)] = static () => HPD.Agent.Settings.Describe<ModelCatalogClientSettings>(),
        [typeof(RealtimeAudioFormatSettings)] = static () => HPD.Agent.Settings.DescribeValue<RealtimeAudioFormatSettings>(),
        [typeof(RealtimeTranscriptionSettings)] = static () => HPD.Agent.Settings.DescribeValue<RealtimeTranscriptionSettings>(),
        [typeof(ImageSizeSettings)] = static () => HPD.Agent.Settings.DescribeValue<ImageSizeSettings>(),
        [typeof(HPD.Agent.ReasoningOptions)] = static () => HPD.Agent.Settings.DescribeValue<HPD.Agent.ReasoningOptions>(),
        [typeof(SystemInstructionsSettings)] = static () => HPD.Agent.Settings.Describe<SystemInstructionsSettings>(),
        [typeof(AgentToolsSettings)] = static () => HPD.Agent.Settings.Describe<AgentToolsSettings>(),
        [typeof(AgentContextSettings)] = static () => HPD.Agent.Settings.Describe<AgentContextSettings>(),
        [typeof(StreamingSettings)] = static () => HPD.Agent.Settings.Describe<StreamingSettings>(),
        [typeof(AgentSecuritySettings)] = static () => HPD.Agent.Settings.Describe<AgentSecuritySettings>(),
        [typeof(AgentSandboxSettings)] = static () => HPD.Agent.Settings.Describe<AgentSandboxSettings>(),
        [typeof(HPD.Agent.Goals.GoalSettings)] = static () => HPD.Agent.Settings.Describe<HPD.Agent.Goals.GoalSettings>(),
        [typeof(HPD.Agent.Goals.GoalPolicySettings)] = static () => HPD.Agent.Settings.Describe<HPD.Agent.Goals.GoalPolicySettings>(),
        [typeof(ToolGraphSettings)] = static () => HPD.Agent.Settings.Describe<ToolGraphSettings>(),
        [typeof(EnvironmentSettings)] = static () => HPD.Agent.Settings.Describe<EnvironmentSettings>(),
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
            if (schemaType == typeof(AgentConfig) || schemaType == typeof(AgentRunConfig) || schemaType == typeof(SubAgentRunConfig) || schemaType == typeof(SubAgentRunDefaults))
                AddExtensionSections(schema, schemaType != typeof(AgentConfig), AgentSettingsSections.Describe());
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
        foreach (var (path, type) in described.WholeValues)
        {
            // A member inside a nested group is keyed by its dotted wire path; walk to the schema that holds it.
            var segments = path.Split('.');
            var holder = schema;
            var holderJson = described.Schema;
            for (var i = 0; i < segments.Length - 1 && holder?.Properties is not null; i++)
            {
                holder = holder.Properties.TryGetValue(segments[i], out var child) ? child as OpenApiSchema : null;
                holderJson = holderJson["properties"]?[segments[i]] as JsonObject ?? holderJson;
            }
            var name = segments[^1];
            if (holder?.Properties is null)
                continue;
            var resolved = await context.GetOrCreateSchemaAsync(type, null, cancellationToken).ConfigureAwait(false);
            var memberJson = holderJson["properties"]?[name];
            // A list of whole values is an array whose items are the record's own schema.
            var isList = memberJson?["type"] is JsonValue listType && listType.TryGetValue<string>(out var listName) && listName == "array";
            if (isList)
            {
                var list = new OpenApiSchema { Type = JsonSchemaType.Array, Items = resolved };
                foreach (var (key, value) in memberJson!.AsObject())
                    if (key.StartsWith("x-", StringComparison.Ordinal) && value is not null)
                        (list.Extensions ??= new Dictionary<string, IOpenApiExtension>())[key] = new JsonNodeExtension(value.DeepClone());
                holder.Properties[name] = list;
                continue;
            }
            var nullable = memberJson?["type"] is JsonArray types && types.Any(static item => item?.GetValue<string>() == "null");
            if (nullable)
            {
                var wrapper = new OpenApiSchema { AnyOf = [new OpenApiSchema { Type = JsonSchemaType.Null }, resolved] };
                // The run flags describe the member, so they stay on the wrapper the member is now described by.
                foreach (var (key, value) in memberJson!.AsObject())
                    if (key.StartsWith("x-", StringComparison.Ordinal) && value is not null)
                        (wrapper.Extensions ??= new Dictionary<string, IOpenApiExtension>())[key] = new JsonNodeExtension(value.DeepClone());
                holder.Properties[name] = wrapper;
            }
            else
                holder.Properties[name] = resolved;
        }
    }

    /// <summary>
    /// A setting section declared in a library outside core is a member of the definition and of a run like any core section, but no core
    /// type has a property for it, so the exporter cannot see it. Each section the host registered is added here by its own schema, and a run lists
    /// only the sections a run may change. A host that loads no such library gets the document it always did.
    /// </summary>
    internal static void AddExtensionSections(OpenApiSchema schema, bool run, IEnumerable<AgentSectionDescription> sections)
    {
        foreach (var section in sections)
        {
            if (run && !section.RunSettable)
                continue;
            schema.Properties ??= new Dictionary<string, IOpenApiSchema>();
            schema.Properties[section.Name] = Convert(section.Schema);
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
