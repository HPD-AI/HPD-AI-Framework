using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent;

/// <summary>Generated config contract associated with a component identity.</summary>
public sealed record ConfigDefinition(string Identity, Type ComponentType, ConfigContract Contract);

internal sealed record ComposedHarnessConfig(object? OwnerConfig, ImmutableDictionary<string, object> MiddlewareConfigs);

/// <summary>One run layer of a composed harness configuration: the owner's overrides and those of each middleware it patches, by identity.</summary>
internal sealed record ComposedRunLayer(object? Owner, ImmutableDictionary<string, object> Middlewares);

/// <summary>Composes harness-owned and declared middleware configuration into one tree.</summary>
public sealed class ComposedHarnessConfigurationContract : ConfigContract
{
    private readonly ConfigContract? _owner;
    private readonly IReadOnlyList<ConfigDefinition> _middleware;
    private readonly Dictionary<string, ConfigDefinition> _byName;
    private readonly ConfigSchema _schema;

    public ComposedHarnessConfigurationContract(ConfigContract? owner, IReadOnlyList<ConfigDefinition> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _owner = owner;
        _middleware = middleware.ToArray();
        _byName = new(StringComparer.Ordinal);
        foreach (var definition in _middleware)
        {
            if (string.IsNullOrWhiteSpace(definition.Identity) || !_byName.TryAdd(definition.Identity, definition))
                throw new InvalidOperationException($"Duplicate or empty middleware identity '{definition.Identity}'.");
        }
        var properties = owner?.Schema.Properties is { } ownerProperties
            ? new Dictionary<string, ConfigSchema>(ownerProperties, StringComparer.Ordinal)
            : new Dictionary<string, ConfigSchema>(StringComparer.Ordinal);
        if (properties.ContainsKey("middlewares"))
            throw new InvalidOperationException("The harness configuration property 'middlewares' is reserved.");
        properties.Add("middlewares", new ConfigSchema(ConfigKind.MiddlewareList, false,
            _byName.ToDictionary(pair => pair.Key, pair => pair.Value.Contract.Schema, StringComparer.Ordinal)));
        _schema = new(ConfigKind.Object, false, properties);
    }

    public override Type ConfigurationType => _owner?.ConfigurationType ?? typeof(ComposedHarnessConfig);
    public override ConfigSchema Schema => _schema;
    public override bool SupportsRunOverrides => _owner?.SupportsRunOverrides == true || _middleware.Any(item => item.Contract.SupportsRunOverrides);
    public override bool HasValidator => _owner?.HasValidator == true || _middleware.Any(item => item.Contract.HasValidator);

    internal JsonElement EncodeOwnerConfig(object value)
    {
        if (_owner is null)
            throw Error("HarnessConfigTypeMismatch", "config", "This harness has no owner configuration contract.");
        _owner.Validate(value);
        return _owner.Encode(value);
    }

    public override object CreateDefaults() => new ComposedHarnessConfig(_owner?.CreateDefaults(),
        _middleware.ToImmutableDictionary(item => item.Identity, item => item.Contract.CreateDefaults(), StringComparer.Ordinal));

    public override JsonElement Encode(object value)
    {
        if (value is not ComposedHarnessConfig settings)
            throw Error("HarnessConfigTypeMismatch", "config", "Expected composed harness configuration.");
        var root = _owner is null ? new JsonObject() : JsonNode.Parse(_owner.Encode(settings.OwnerConfig!).GetRawText()) as JsonObject
            ?? throw Error("HarnessConfigInvalidType", "config", "Expected an object.");
        var entries = new JsonArray();
        foreach (var definition in _middleware)
        {
            if (!settings.MiddlewareConfigs.TryGetValue(definition.Identity, out var current))
                throw Error("HarnessConfigInvalidValue", "config.middlewares", "Middleware configuration is missing.");
            entries.Add((JsonNode)new JsonObject { ["name"] = definition.Identity, ["config"] = JsonNode.Parse(definition.Contract.Encode(current).GetRawText()) });
        }
        root["middlewares"] = entries;
        return JsonSerializer.SerializeToElement(root, HPDJsonContext.Default.JsonObject);
    }

    public override object Decode(JsonElement json)
    {
        ConfigJson.Object(json, Schema.Properties!.Keys.ToArray(), "config");
        var root = JsonNode.Parse(json.GetRawText()) as JsonObject
            ?? throw Error("HarnessConfigInvalidType", "config", "Expected an object.");
        root.Remove("middlewares");
        var owner = _owner?.Decode(JsonSerializer.SerializeToElement(root, HPDJsonContext.Default.JsonObject));
        if (!json.TryGetProperty("middlewares", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw Error("HarnessConfigInvalidType", "config.middlewares", "Expected a middleware entry array.");
        var values = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.Ordinal);
        foreach (var entry in entries.EnumerateArray())
        {
            ConfigJson.Object(entry, ["name", "config"], "config.middlewares");
            if (!entry.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String ||
                nameValue.GetString() is not { Length: > 0 } name || !_byName.TryGetValue(name, out var definition))
                throw Error("MiddlewareNotDeclared", "config.middlewares", "Middleware is not configurable for this harness.");
            if (!entry.TryGetProperty("config", out var configuration) || values.ContainsKey(name))
                throw Error("HarnessConfigInvalidValue", "config.middlewares", "Middleware configuration is missing or duplicated.");
            values.Add(name, definition.Contract.Decode(configuration));
        }
        if (values.Count != _middleware.Count)
            throw Error("HarnessConfigInvalidValue", "config.middlewares", "Middleware defaults are incomplete.");
        return new ComposedHarnessConfig(owner, values.ToImmutable());
    }

    public override void Validate(object value)
    {
        if (value is not ComposedHarnessConfig settings)
            throw Error("HarnessConfigTypeMismatch", "config", "Expected composed harness configuration.");
        if (_owner is not null) _owner.Validate(settings.OwnerConfig!);
        foreach (var definition in _middleware) definition.Contract.Validate(settings.MiddlewareConfigs[definition.Identity]);
    }

    /// <summary>
    /// Reads a run layer: the owner's members and resets go to the owner's overrides, and each entry of <c>middlewares</c> (with the
    /// resets under <c>/middlewares/{identity}</c>) goes to that middleware's overrides, by identity.
    /// </summary>
    internal override object ReadRun(JsonElement? config, IReadOnlyList<string>? resets, string path)
    {
        if (config is { } value && value.ValueKind != JsonValueKind.Object)
            throw Error("HarnessConfigInvalidType", path, "Expected an object.");
        var ownerResets = new List<string>();
        var middlewareResets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var pointer in resets ?? [])
        {
            string[] segments;
            try { segments = ConfigOverrideSupport.Pointer(pointer, path); }
            catch (AgentRunConfigurationException ex) { throw RunError(ex); }
            if (!string.Equals(segments[0], "middlewares", StringComparison.Ordinal)) { ownerResets.Add(pointer); continue; }
            if (segments.Length < 3 || !_byName.ContainsKey(segments[1]))
                throw Error("HarnessResetInvalid", path + ".resets", "Reset must target a declared middleware setting.");
            var rest = pointer["/middlewares/".Length..];
            var slash = rest.IndexOf('/');
            if (!middlewareResets.TryGetValue(segments[1], out var list)) middlewareResets[segments[1]] = list = [];
            list.Add(rest[slash..]);
        }

        // Split the object into the owner's members and the middleware entries, keeping every member (duplicates included) for its reader.
        var ownerMembers = new List<JsonProperty>();
        JsonElement? entries = null;
        if (config is { } object1)
            foreach (var property in object1.EnumerateObject())
            {
                if (!string.Equals(property.Name, "middlewares", StringComparison.Ordinal)) { ownerMembers.Add(property); continue; }
                if (entries is not null) throw Error("HarnessConfigDuplicateProperty", path + ".middlewares", "Duplicate setting.");
                entries = property.Value;
            }
        object? owner = null;
        if (_owner is null)
        {
            if (ownerMembers.Count > 0)
                throw Error("HarnessConfigUnknownProperty", path + "." + ownerMembers[0].Name, "Unknown setting; names are case-sensitive.");
            if (ownerResets.Count > 0) throw Error("HarnessResetInvalid", path + ".resets", "Reset must target a declared setting.");
        }
        else if (ownerMembers.Count > 0 || ownerResets.Count > 0)
            owner = _owner.ReadRun(OwnerJson(ownerMembers), ownerResets, path);

        var layers = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.Ordinal);
        if (entries is { } array)
        {
            if (array.ValueKind != JsonValueKind.Array) throw Error("HarnessConfigInvalidType", path + ".middlewares", "Expected a middleware entry array.");
            var index = 0;
            foreach (var entry in array.EnumerateArray())
            {
                var entryPath = $"{path}.middlewares[{index++}]";
                var (name, patch) = ReadMiddlewareEntry(entry, entryPath);
                if (layers.ContainsKey(name))
                    throw Error("DuplicateMiddleware", entryPath + ".name", "Duplicate middleware identity.");
                if (!_byName.TryGetValue(name, out var definition))
                    throw Error("MiddlewareNotDeclared", entryPath + ".name", "Middleware is not configurable for this harness.");
                middlewareResets.TryGetValue(name, out var pointers);
                var empty = patch is not { } given || given.ValueKind == JsonValueKind.Object && !given.EnumerateObject().Any();
                // An entry that gives nothing and has no resets changes nothing (it still names the middleware once).
                layers.Add(name, empty && pointers is null ? EmptyEntry : definition.Contract.ReadRun(patch, pointers, entryPath + ".config"));
            }
        }
        foreach (var (name, pointers) in middlewareResets)
            if (!layers.TryGetValue(name, out var existing) || ReferenceEquals(existing, EmptyEntry))
                layers[name] = _byName[name].Contract.ReadRun(null, pointers, $"{path}.middlewares[{name}]");
        foreach (var name in layers.Where(pair => ReferenceEquals(pair.Value, EmptyEntry)).Select(pair => pair.Key).ToArray())
            layers.Remove(name);
        return new ComposedRunLayer(owner, layers.ToImmutable());
    }

    private static readonly object EmptyEntry = new();

    private static JsonElement OwnerJson(List<JsonProperty> members) => ConfigJson.Encode(writer =>
    {
        writer.WriteStartObject();
        foreach (var member in members) member.WriteTo(writer);
        writer.WriteEndObject();
    });

    internal override object LayerRun(object lower, object higher, string lowerLayer, string higherLayer, string path)
    {
        var first = (ComposedRunLayer)lower; var second = (ComposedRunLayer)higher;
        var owner = first.Owner is null ? second.Owner : second.Owner is null ? first.Owner
            : _owner!.LayerRun(first.Owner, second.Owner, lowerLayer, higherLayer, path);
        var middlewares = first.Middlewares.ToBuilder();
        foreach (var (name, layer) in second.Middlewares)
            middlewares[name] = middlewares.TryGetValue(name, out var existing)
                ? _byName[name].Contract.LayerRun(existing, layer, lowerLayer, higherLayer, $"{path}.middlewares[{name}]")
                : layer;
        return new ComposedRunLayer(owner, middlewares.ToImmutable());
    }

    internal override object ApplyRun(object layer, object definition, string path)
    {
        var run = (ComposedRunLayer)layer; var current = (ComposedHarnessConfig)definition;
        var owner = run.Owner is null ? current.OwnerConfig : _owner!.ApplyRun(run.Owner, current.OwnerConfig!, path);
        var middlewares = current.MiddlewareConfigs.ToBuilder();
        foreach (var (name, value) in run.Middlewares)
            middlewares[name] = _byName[name].Contract.ApplyRun(value, current.MiddlewareConfigs[name], $"{path}.middlewares[{name}]");
        return new ComposedHarnessConfig(owner, middlewares.ToImmutable());
    }

    public override object CreateHandle(object agentToken, string owner, object value) =>
        _owner is null ? value : _owner.CreateHandle(agentToken, owner, ((ComposedHarnessConfig)value).OwnerConfig!);
}
