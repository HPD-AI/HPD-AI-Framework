using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using HPD.Agent.Providers;

namespace HPD.Agent.Serialization;

/// <summary>Explicit provider-aware serialization authority for semantic agent inputs.</summary>
public sealed class AgentInputCodec
{
    private readonly IReadOnlyDictionary<Type, AgentInputDescriptor> _byType;
    private readonly IReadOnlyDictionary<string, AgentInputDescriptor> _byDiscriminator;
    private readonly AgentInputComposition _composition;

    /// <summary>Creates an input codec bound to the provider composition used by the target agent.</summary>
    public AgentInputCodec(ProviderComposition providerComposition)
        : this(providerComposition, AgentInputCompositionHost.ResolveDefault())
    {
    }

    /// <summary>Creates an input codec for one exact input composition.</summary>
    public AgentInputCodec(
        ProviderComposition providerComposition,
        AgentInputComposition inputComposition)
    {
        ProviderComposition = providerComposition ?? throw new ArgumentNullException(nameof(providerComposition));
        _composition = inputComposition ?? throw new ArgumentNullException(nameof(inputComposition));
        _byType = _composition.Inputs.ToDictionary(static entry => entry.InputType);
        _byDiscriminator = _composition.Inputs.ToDictionary(
            static entry => entry.Discriminator,
            StringComparer.Ordinal);
    }

    /// <summary>Gets the immutable provider composition used for run-config encoding.</summary>
    public ProviderComposition ProviderComposition { get; }

    /// <summary>Gets the immutable semantic input composition.</summary>
    public AgentInputComposition Composition => _composition;

    /// <summary>Gets the immutable input compatibility digest.</summary>
    public string Digest => _composition.Digest;

    /// <summary>Determines whether an input belongs to the explicit public submission surface.</summary>
    public static bool IsPublicInput(AgentInputEvent input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (HPDApplicationCompositionHost.TryGetApplication(out var application))
            return application.Inputs.IsPublic(input.GetType());
        if (AgentInputCompositionHost.TryGetDefaultApplication(out var defaultApplication))
            return defaultApplication.IsPublic(input.GetType());
        if (AgentInputCompositionHost.TryComposeRegisteredModules(out var modules))
            return modules.IsPublic(input.GetType());
        throw new InvalidOperationException(
            "No generated agent input composition is registered.");
    }

    /// <summary>Determines whether this codec's composition exposes the input publicly.</summary>
    public bool IsPublic(AgentInputEvent input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return _composition.IsPublic(input.GetType());
    }

    /// <summary>Hydrates an untrusted public input, rejecting runtime-owned continuation contracts.</summary>
    public AgentInputEvent DeserializePublic(string json)
    {
        var input = Deserialize(json);
        return IsPublic(input) ? input : throw new JsonException("Input is reserved for the internal runtime.");
    }

    /// <summary>Serializes one semantic input and its typed provider run configuration.</summary>
    public string Serialize(AgentInputEvent input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!_byType.TryGetValue(input.GetType(), out var entry))
            throw new JsonException($"Agent input type '{input.GetType().FullName}' is not supported by this input codec.");
        if (input.RunConfig is not null)
            ThrowIfNotPortable("runConfig", input.RunConfig);
        if (input.SubAgentRunConfigs is not null)
        {
            var index = 0;
            foreach (var child in input.SubAgentRunConfigs)
                ThrowIfNotPortable($"subAgentRunConfigs[{index++}]", child);
        }
        var payload = JsonSerializer.Serialize(input, entry.JsonTypeInfo);
        var prefix = $"\"version\":{JsonSerializer.Serialize(AgentEventWireFormat.Version, AgentEventJsonContext.Default.String)}," +
            $"\"type\":{JsonSerializer.Serialize(entry.Discriminator, AgentEventJsonContext.Default.String)}";
        var envelope = payload == "{}" ? $"{{{prefix}}}" : payload.Insert(1, prefix + ",");
        if (input.RunConfig is null && input.SubAgentRunConfigs is null)
            return envelope;
        var root = JsonNode.Parse(envelope) as JsonObject
            ?? throw new JsonException("Agent input did not serialize to an object.");
        if (input.RunConfig is not null)
        {
            var runConfig = JsonNode.Parse(
                HpdAgentConfigSerializer.Serialize(input.RunConfig, ProviderComposition)) as JsonObject
                ?? throw new JsonException("Agent run configuration did not serialize to an object.");
            WriteHarnessOverrideLayers(runConfig, input.RunConfig.HarnessOverrideLayers);
            root["runConfig"] = runConfig;
        }
        if (input.SubAgentRunConfigs is not null)
        {
            var children = new JsonArray();
            foreach (var childEntry in input.SubAgentRunConfigs)
            {
                var child = JsonNode.Parse(HpdAgentConfigSerializer.Serialize(childEntry, ProviderComposition))
                    as JsonObject ?? throw new JsonException("Subagent run configuration did not serialize to an object.");
                child["target"] = JsonSerializer.SerializeToNode(childEntry.Target, AgentEventJsonContext.Default.SubAgentTarget);
                child["clientPropagation"] = JsonSerializer.SerializeToNode(
                    childEntry.ClientPropagation,
                    AgentEventJsonContext.Default.SubAgentClientPropagation);
                child["propagationScopes"] = JsonSerializer.SerializeToNode(
                    childEntry.PropagationScopes,
                    AgentEventJsonContext.Default.ListSubAgentClientPropagationScope);
                var portableScopes = new JsonArray();
                foreach (var scope in childEntry.PropagationScopes)
                {
                    portableScopes.Add(JsonNode.Parse(JsonSerializer.Serialize(
                        HpdAgentConfigSerializer.Serialize(
                        new AgentRunConfig
                        {
                            Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(scope.Client) }
                        },
                        ProviderComposition),
                        AgentEventJsonContext.Default.String)));
                }
                child["portablePropagationScopes"] = portableScopes;
                child["descendantDefaults"] = JsonSerializer.SerializeToNode(
                    childEntry.DescendantDefaults, AgentEventJsonContext.Default.SubAgentRunDefaults);
                child["handoffCompaction"] = JsonSerializer.SerializeToNode(
                    childEntry.HandoffCompaction, AgentEventJsonContext.Default.CompactionSpecification);
                WriteHarnessOverrideLayers(child, childEntry.HarnessOverrideLayers);
                children.Add((JsonNode)child);
            }
            root["subAgentRunConfigs"] = children;
        }
        return root.ToJsonString(AgentEventJsonContext.Default.Options);
    }

    /// <summary>Hydrates one semantic input and its typed provider run configuration.</summary>
    public AgentInputEvent Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var document = JsonDocument.Parse(json);
        AgentEventWireFormat.Validate(document.RootElement, "input");
        if (!document.RootElement.TryGetProperty("type", out var typeProperty) || typeProperty.ValueKind != JsonValueKind.String)
            throw new JsonException("Agent input envelope requires a string 'type' property.");
        var discriminator = typeProperty.GetString()!;
        if (!_byDiscriminator.TryGetValue(discriminator, out var entry))
            throw new UnknownAgentInputDiscriminatorException(discriminator, Digest);
        using var payload = StripEnvelope(document.RootElement, entry.JsonTypeInfo);
        var input = payload.RootElement.Deserialize(entry.JsonTypeInfo) as AgentInputEvent
            ?? throw new JsonException($"Agent input '{discriminator}' hydrated to an invalid value.");
        AgentRunConfig? decodedRunConfig = null;
        if (document.RootElement.TryGetProperty("runConfig", out var runConfig) &&
            runConfig.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            var runConfigNode = JsonNode.Parse(runConfig.GetRawText()) as JsonObject
                ?? throw new JsonException("Agent run configuration must be an object.");
            var layers = ReadHarnessOverrideLayers(runConfigNode);
            runConfigNode.Remove("harnessOverrideLayers");
            decodedRunConfig = HpdAgentConfigSerializer.DeserializeRunConfig(
                runConfigNode.ToJsonString(), ProviderComposition);
            if (decodedRunConfig is not null)
                decodedRunConfig.HarnessOverrideLayers = layers;
        }
        IReadOnlyList<SubAgentRunConfig>? decodedSubAgentRunConfigs = null;
        if (document.RootElement.TryGetProperty("subAgentRunConfigs", out var subAgentRunConfigs) &&
            subAgentRunConfigs.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (subAgentRunConfigs.ValueKind != JsonValueKind.Array)
                throw new JsonException("subAgentRunConfigs must be an array.");
            var decodedEntries = new List<SubAgentRunConfig>();
            foreach (var childEntry in subAgentRunConfigs.EnumerateArray())
            {
                var childCore = JsonNode.Parse(childEntry.GetRawText())!.AsObject();
                var target = childCore["target"] is { } targetNode
                    ? targetNode.Deserialize(AgentEventJsonContext.Default.SubAgentTarget)
                    : SubAgentTarget.All;
                var clientInheritance = childCore["clientInheritance"] is { } inheritanceNode
                    ? inheritanceNode.Deserialize(AgentEventJsonContext.Default.AgentClientInheritance)
                    : new AgentClientInheritance();
                childCore.Remove("target");
                childCore.Remove("clientInheritance");
                childCore.Remove("clientPropagation");
                childCore.Remove("propagationScopes");
                childCore.Remove("portablePropagationScopes");
                childCore.Remove("descendantDefaults");
                childCore.Remove("handoffCompaction");
                var layers = ReadHarnessOverrideLayers(childCore);
                childCore.Remove("harnessOverrideLayers");
                var decoded = HpdAgentConfigSerializer.DeserializeRunConfig(
                    childCore.ToJsonString(), ProviderComposition) ?? new AgentRunConfig();
                var propagation = childEntry.TryGetProperty("clientPropagation", out var propagationElement)
                    ? propagationElement.Deserialize(AgentEventJsonContext.Default.SubAgentClientPropagation)
                    : SubAgentClientPropagation.DirectChildren;
                var child = AgentRunConfigSnapshot.Promote(
                    decoded, ProviderComposition, propagation, target, clientInheritance);
                if (childEntry.TryGetProperty("propagationScopes", out var scopes))
                    child.PropagationScopes = scopes.Deserialize(
                        AgentEventJsonContext.Default.ListSubAgentClientPropagationScope) ?? [];
                if (childEntry.TryGetProperty("portablePropagationScopes", out var portableScopes))
                {
                    var portable = portableScopes.Deserialize(
                        AgentEventJsonContext.Default.StringArray) ?? [];
                    if (portable.Length != child.PropagationScopes.Count)
                        throw new JsonException("portablePropagationScopes must match propagationScopes.");
                    child.PropagationScopes = child.PropagationScopes.Select((scope, index) =>
                    {
                        var client = HpdAgentConfigSerializer.DeserializeRunConfig(
                            portable[index], ProviderComposition)
                            ?? throw new JsonException("Propagation scope client could not be read.");
                        return scope with
                        {
                            Client = client.Clients.Chat.GetValueOrDefault() is { } chat
                                    ? chat.Apply(new ChatClientConfig(), "propagationScopes.client")
                                    : throw new JsonException("Propagation scope requires a Chat client.")
                        };
                    }).ToList();
                }
                if (childEntry.TryGetProperty("handoffCompaction", out var handoff))
                    child.HandoffCompaction = handoff.Deserialize(AgentEventJsonContext.Default.CompactionSpecification);
                if (childEntry.TryGetProperty("descendantDefaults", out var defaults))
                    child.DescendantDefaults = defaults.Deserialize(AgentEventJsonContext.Default.SubAgentRunDefaults);
                child.HarnessOverrideLayers = layers;
                decodedEntries.Add(child);
            }
            decodedSubAgentRunConfigs = decodedEntries.AsReadOnly();
        }
        return input with
        {
            RunConfig = decodedRunConfig,
            SubAgentRunConfigs = decodedSubAgentRunConfigs
        };
    }

    private static void WriteHarnessOverrideLayers(
        JsonObject destination,
        IReadOnlyList<List<HarnessRunOverride>>? layers)
    {
        if (layers is not { Count: > 0 })
            return;
        destination["harnessOverrideLayers"] = JsonSerializer.SerializeToNode(
            layers,
            AgentEventJsonContext.Default.ListListHarnessRunOverride);
    }

    private static List<List<HarnessRunOverride>>? ReadHarnessOverrideLayers(JsonObject source)
        => source.TryGetPropertyValue("harnessOverrideLayers", out var layers) &&
           layers is not null
            ? layers.Deserialize(AgentEventJsonContext.Default.ListListHarnessRunOverride)
            : null;

    private static JsonDocument StripEnvelope(JsonElement root, JsonTypeInfo typeInfo)
    {
        var known = typeInfo.Properties.Select(static property => property.Name).ToHashSet(StringComparer.Ordinal);
        var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("version") || property.NameEquals("type") ||
                    property.NameEquals("runConfig") || property.NameEquals("subAgentRunConfigs"))
                    continue;
                if (known.Contains(property.Name))
                    property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return JsonDocument.Parse(stream.ToArray());
    }

    /// <summary>
    /// The public run-configuration members that hold live objects or in-process settings and are not written by
    /// <see cref="Serialize"/>. A serialized input that set one would run without it, so serializing refuses it.
    /// </summary>
    /// <remarks>Kept in step with the <c>[JsonIgnore]</c> members of the run-configuration types by a test.</remarks>
    internal static IReadOnlyList<(string Path, string Description, Func<AgentRunConfig, bool> IsSet)> NonPortableRunConfigMembers { get; } =
    [
        ("featureRunConfigs", "feature run configurations are live objects", static c => c.FeatureRunConfigs is { Count: > 0 }),
        ("runtimeMiddleware", "middleware instances run in this process", static c => c.RuntimeMiddleware is { Count: > 0 }),
        ("evaluations", "evaluation configuration holds live evaluators", static c => c.Evaluations is not null),
        ("tools.mode", "the tool mode is not written to the wire", static c => c.Tools?.Mode.IsSpecified == true),
        ("tools.additional", "additional functions run in this process", static c => c.Tools?.Additional is { IsSpecified: true, Value.IsDefaultOrEmpty: false }),
        ("tools.clientAppProviders", "client app providers are resolved in this process", static c => c.Tools?.ClientAppProviders is { IsSpecified: true, Value.IsDefaultOrEmpty: false }),
        ("context.sharedProperties", "shared properties are read from this process's context", static c => c.Context?.SharedProperties is { IsSpecified: true, Value.Count: > 0 }),
        ("streaming.callback", "a callback is a delegate in this process", static c => c.Streaming?.Callback.GetValueOrDefault() is not null),
    ];

    private static void ThrowIfNotPortable(string path, AgentRunConfig config)
    {
        foreach (var (member, description, isSet) in NonPortableRunConfigMembers)
            if (isSet(config))
                throw AgentConfigCopies.RuntimeOnly($"{path}.{member}", description);
    }
}
