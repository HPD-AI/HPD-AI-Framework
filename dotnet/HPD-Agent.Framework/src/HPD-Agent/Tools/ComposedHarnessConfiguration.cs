using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent;

/// <summary>Generated config contract associated with a component identity.</summary>
public sealed record ConfigDefinition(string Identity, Type ComponentType, ConfigContract Contract);

/// <summary>A harness's effective configuration: its own settings and the settings of each middleware it declares, by identity.</summary>
internal sealed record ComposedHarnessConfig(object? OwnerConfig, ImmutableDictionary<string, object> MiddlewareConfigs);

/// <summary>The settings a run entry for a harness sets: its own, and each declared middleware's by identity.</summary>
internal sealed record ComposedRunValue(object? Owner, ImmutableDictionary<string, object> Middlewares);

/// <summary>
/// Composes harness-owned and declared middleware configuration into one tree: the harness's own members and a reserved
/// <c>middlewares</c> array of <c>{ name, config }</c> entries. Every member is read, layered and reset by the settings code of its own
/// record; this class only routes members and reset pointers (<c>/middlewares/{identity}/{member}</c>) to the record they belong to.
/// </summary>
public sealed class ComposedHarnessConfigurationContract : ConfigContract
{
    private const string Reserved = "middlewares";
    private readonly ConfigContract? _owner;
    private readonly IReadOnlyList<ConfigDefinition> _middleware;
    private readonly Dictionary<string, ConfigDefinition> _byName;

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
        if (owner?.Schema["properties"] is JsonObject ownerProperties && ownerProperties.ContainsKey(Reserved))
            throw new InvalidOperationException("The harness configuration property 'middlewares' is reserved.");
    }

    /// <summary>Returns the contract the runtime uses for <paramref name="factory"/>: its own settings with the settings of its declared middleware composed in, or null when it has neither.</summary>
    internal static ConfigContract? For(ToolHarnessFactory factory)
    {
        if (factory.Configuration is ComposedHarnessConfigurationContract) return factory.Configuration;
        var middleware = (factory.Middleware ?? []).Concat(factory.EagerMiddleware ?? [])
            .Select(descriptor => descriptor.Config).OfType<ConfigDefinition>().ToArray();
        return middleware.Length > 0 ? new ComposedHarnessConfigurationContract(factory.Configuration, middleware) : factory.Configuration;
    }

    /// <summary>The pointer prefix of one middleware's settings in a harness entry's resets (<c>/middlewares/{identity}</c>, escaped).</summary>
    internal static string MiddlewarePointer(string identity) => "/" + Reserved + "/" + identity.Replace("~", "~0").Replace("/", "~1");

    public override Type ConfigurationType => _owner?.ConfigurationType ?? typeof(ComposedHarnessConfig);

    public override JsonObject Schema
    {
        get
        {
            var schema = _owner?.Schema ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = false };
            var names = new JsonArray();
            foreach (var definition in _middleware) names.Add((JsonNode?)JsonValue.Create(definition.Identity));
            ((JsonObject)schema["properties"]!)[Reserved] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["name"] = new JsonObject { ["type"] = "string", ["enum"] = names }, ["config"] = new JsonObject { ["type"] = "object" } },
                    ["additionalProperties"] = false
                }
            };
            return schema;
        }
    }

    public override bool SupportsRunOverrides => _owner?.SupportsRunOverrides == true || _middleware.Any(item => item.Contract.SupportsRunOverrides);
    public override bool HasValidator => _owner?.HasValidator == true || _middleware.Any(item => item.Contract.HasValidator);

    /// <summary>Returns <paramref name="current"/> with the harness's own settings replaced by <paramref name="owner"/>.</summary>
    internal ComposedHarnessConfig WithOwner(ComposedHarnessConfig current, object owner)
    {
        if (_owner is null)
            throw Error("HarnessConfigTypeMismatch", "config", "This harness has no owner configuration contract.");
        if (owner.GetType() != _owner.ConfigurationType)
            throw Error("HarnessConfigTypeMismatch", "config", "Configuration must have its exact generated settings type.");
        _owner.Validate(owner);
        return current with { OwnerConfig = owner };
    }

    /// <summary>Returns <paramref name="current"/> with one declared middleware's settings replaced.</summary>
    internal ComposedHarnessConfig WithMiddleware(ComposedHarnessConfig current, ConfigDefinition definition, object value)
    {
        if (!_byName.TryGetValue(definition.Identity, out var declared) || declared.Contract.ConfigurationType != value.GetType())
            throw Error("HarnessConfigTypeMismatch", "config", $"Middleware '{definition.Identity}' is not declared with this configuration type.");
        declared.Contract.Validate(value);
        return current with { MiddlewareConfigs = current.MiddlewareConfigs.SetItem(definition.Identity, value) };
    }

    public override object CreateDefaults() => new ComposedHarnessConfig(_owner?.CreateDefaults(),
        _middleware.ToImmutableDictionary(item => item.Identity, item => item.Contract.CreateDefaults(), StringComparer.Ordinal));

    public override JsonElement Encode(object value)
    {
        if (value is not ComposedHarnessConfig settings)
            throw Error("HarnessConfigTypeMismatch", "config", "Expected composed harness configuration.");
        var middleware = _middleware.Where(definition =>
            settings.MiddlewareConfigs.TryGetValue(definition.Identity, out var current) && definition.Contract.AnySet(current))
            .ToDictionary(static definition => definition.Identity, definition => settings.MiddlewareConfigs[definition.Identity], StringComparer.Ordinal);
        return Write(settings.OwnerConfig, middleware);
    }

    private JsonElement Write(object? owner, IReadOnlyDictionary<string, object> middleware)
    {
        var root = new JsonObject();
        if (_owner is not null && owner is not null && _owner.AnySet(owner))
            foreach (var property in _owner.Encode(owner).EnumerateObject())
                root[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        if (middleware.Count > 0)
        {
            var entries = new JsonArray();
            foreach (var definition in _middleware)
                if (middleware.TryGetValue(definition.Identity, out var current))
                    entries.Add((JsonNode)new JsonObject { ["name"] = definition.Identity, ["config"] = JsonNode.Parse(definition.Contract.Encode(current).GetRawText()) });
            root[Reserved] = entries;
        }
        using var document = JsonDocument.Parse(root.ToJsonString());
        return document.RootElement.Clone();
    }

    public override object Decode(JsonElement json, string path = "config")
    {
        var (ownerJson, entries) = Split(json, path, run: false);
        var owner = _owner?.Decode(ownerJson, path);
        var values = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.Ordinal);
        foreach (var definition in _middleware)
        {
            if (entries.TryGetValue(definition.Identity, out var entry))
                values[definition.Identity] = entry.Config is { } config
                    ? definition.Contract.Decode(config, entry.Path + ".config")
                    : definition.Contract.CreateDefaults();
            else values[definition.Identity] = definition.Contract.CreateDefaults();
        }
        return new ComposedHarnessConfig(owner, values.ToImmutable());
    }

    public override void Validate(object value)
    {
        if (value is not ComposedHarnessConfig settings)
            throw Error("HarnessConfigTypeMismatch", "config", "Expected composed harness configuration.");
        if (_owner is not null) _owner.Validate(settings.OwnerConfig!);
        foreach (var definition in _middleware) definition.Contract.Validate(settings.MiddlewareConfigs[definition.Identity]);
    }

    public override object CreateHandle(object agentToken, string owner, object value) =>
        _owner is null ? value : _owner.CreateHandle(agentToken, owner, ((ComposedHarnessConfig)value).OwnerConfig!);

    /// <summary>One <c>{ name, config }</c> entry of the <c>middlewares</c> array.</summary>
    private sealed record Entry(string Path, JsonElement? Config);

    /// <summary>
    /// Splits a harness config object into the part the harness's own record reads and the strictly checked middleware entries.
    /// Duplicate members are kept in the owner part so its reader reports them.
    /// </summary>
    private (JsonElement Owner, Dictionary<string, Entry> Entries) Split(JsonElement json, string path, bool run)
    {
        if (json.ValueKind != JsonValueKind.Object)
            throw Error("override_invalid_type", path, $"{path}: expected an object.");
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        using var buffer = new MemoryStream();
        var sawEntries = false;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in json.EnumerateObject())
            {
                if (property.Name != Reserved)
                {
                    property.WriteTo(writer);
                    continue;
                }
                var location = path + "." + Reserved;
                if (sawEntries) throw Error("override_duplicate_member", location, $"{location} is given more than once.");
                sawEntries = true;
                ReadEntries(property.Value, location, entries);
            }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.ToArray());
        return (document.RootElement.Clone(), entries);
    }

    private void ReadEntries(JsonElement value, string path, Dictionary<string, Entry> entries)
    {
        if (value.ValueKind != JsonValueKind.Array)
            throw Error("override_invalid_type", path, $"{path}: expected a middleware entry array.");
        var index = 0;
        foreach (var element in value.EnumerateArray())
        {
            var entryPath = $"{path}[{index++}]";
            if (element.ValueKind != JsonValueKind.Object)
                throw Error("override_invalid_type", entryPath, $"{entryPath}: expected a middleware entry object.");
            string? name = null; JsonElement? config = null;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                var location = entryPath + "." + property.Name;
                if (!fields.Add(property.Name))
                    throw Error("override_duplicate_member", location, $"{location} is given more than once.");
                switch (property.Name)
                {
                    case "name" when property.Value.ValueKind == JsonValueKind.String: name = property.Value.GetString(); break;
                    case "name": throw Error("override_invalid_value", location, $"{location}: the middleware identity must be a string.");
                    case "config": config = property.Value; break;
                    default: throw Error("override_unknown_member", location, $"{location} is not a known property of a middleware entry.");
                }
            }
            if (string.IsNullOrWhiteSpace(name))
                throw Error("override_invalid_value", entryPath + ".name", $"{entryPath}.name: the middleware identity is required.");
            if (!_byName.ContainsKey(name))
                throw Error("MiddlewareNotDeclared", entryPath + ".name", $"{entryPath}.name: middleware '{name}' is not configurable for this harness.");
            if (!entries.TryAdd(name, new Entry(entryPath, config)))
                throw Error("DuplicateMiddleware", entryPath + ".name", $"{entryPath}.name: middleware '{name}' is given more than once.");
        }
    }

    // A reset pointer is relative to the entry's config: /commands/defaultTimeout names the harness's own member, and
    // /middlewares/{identity}/limit names one member of a declared middleware's settings.
    private (ImmutableArray<string> Owner, Dictionary<string, ImmutableArray<string>.Builder> Middleware) SplitResets(ImmutableArray<string> resets, string resetLocation)
    {
        var owner = ImmutableArray.CreateBuilder<string>();
        var middleware = new Dictionary<string, ImmutableArray<string>.Builder>(StringComparer.Ordinal);
        foreach (var pointer in resets.IsDefault ? ImmutableArray<string>.Empty : resets)
        {
            if (pointer is null || !(pointer == "/" + Reserved || pointer.StartsWith("/" + Reserved + "/", StringComparison.Ordinal)))
            {
                owner.Add(pointer!);
                continue;
            }
            var rest = pointer.Substring(Reserved.Length + 2);
            var slash = rest.IndexOf('/');
            var identity = (slash < 0 ? rest : rest.Substring(0, slash)).Replace("~1", "/").Replace("~0", "~");
            if (!_byName.ContainsKey(identity))
                throw Error("override_reset_unknown", resetLocation, $"{resetLocation}: '{pointer}' does not name a declared middleware of this harness.");
            if (slash < 0 || slash == rest.Length - 1)
                throw Error("override_reset_invalid", resetLocation, $"{resetLocation}: '{pointer}' names a whole middleware; name a member to reset.");
            if (!middleware.TryGetValue(identity, out var list)) middleware[identity] = list = ImmutableArray.CreateBuilder<string>();
            list.Add(rest.Substring(slash));
        }
        return (owner.ToImmutable(), middleware);
    }

    internal override void ValidateRunValue(object value, string path)
    {
        if (_owner is null) throw Error("HarnessConfigTypeMismatch", path, "This harness has no owner configuration contract.");
        _owner.ValidateRunValue(value, path);
    }

    internal override bool AnySet(object value)
    {
        var settings = (ComposedHarnessConfig)value;
        return _owner is not null && settings.OwnerConfig is not null && _owner.AnySet(settings.OwnerConfig)
            || _middleware.Any(definition => settings.MiddlewareConfigs.TryGetValue(definition.Identity, out var current) && definition.Contract.AnySet(current));
    }

    internal override RunPatch ReadPatch(JsonElement? config, IReadOnlyList<string>? resets, string configPath, string resetLocation)
    {
        var pointers = RunPatch.Pointers(resets);
        SplitResets(pointers, resetLocation);
        var (ownerJson, entries) = config is { } json ? Split(json, configPath, run: true) : (default, new Dictionary<string, Entry>());
        object? owner = null;
        if (_owner is not null) owner = _owner.ReadPatch(config is null ? null : ownerJson, null, configPath, resetLocation).Value;
        else if (config is not null && ownerJson.EnumerateObject().Any())
        {
            var first = ownerJson.EnumerateObject().First().Name;
            throw Error("override_unknown_member", configPath + "." + first, $"{configPath}.{first} is not a known setting; names are case-sensitive.");
        }
        var values = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.Ordinal);
        foreach (var (name, entry) in entries)
            values[name] = _byName[name].Contract.ReadPatch(entry.Config, null, entry.Path + ".config", resetLocation).Value;
        return new(new ComposedRunValue(owner, values.ToImmutable()), pointers);
    }

    internal override (JsonElement? Config, List<string>? Resets) WritePatch(RunPatch patch)
    {
        var value = (ComposedRunValue)patch.Value;
        var middleware = value.Middlewares.Where(pair => _byName[pair.Key].Contract.AnySet(pair.Value))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        var written = Write(value.Owner, middleware);
        var empty = !written.EnumerateObject().Any();
        return (empty ? null : written, patch.Resets.IsDefaultOrEmpty ? null : [.. patch.Resets]);
    }

    internal override RunPatch Compose(RunPatch lower, RunPatch higher, string configPath, string resetLocation)
    {
        var low = (ComposedRunValue)lower.Value; var high = (ComposedRunValue)higher.Value;
        var (lowOwner, lowMiddleware) = SplitResets(lower.Resets, resetLocation);
        var (highOwner, highMiddleware) = SplitResets(higher.Resets, resetLocation);
        object? owner = null; var resets = ImmutableArray.CreateBuilder<string>();
        if (_owner is not null)
        {
            var composed = _owner.Compose(new(low.Owner ?? _owner.CreateDefaults(), lowOwner), new(high.Owner ?? _owner.CreateDefaults(), highOwner), configPath, resetLocation);
            owner = composed.Value; resets.AddRange(composed.Resets);
        }
        var values = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.Ordinal);
        foreach (var definition in _middleware)
        {
            var name = definition.Identity;
            if (!low.Middlewares.TryGetValue(name, out var lowValue) && !high.Middlewares.TryGetValue(name, out _)
                && !lowMiddleware.ContainsKey(name) && !highMiddleware.ContainsKey(name)) continue;
            var contract = definition.Contract;
            var composed = contract.Compose(
                new(lowValue ?? contract.CreateDefaults(), lowMiddleware.TryGetValue(name, out var a) ? a.ToImmutable() : ImmutableArray<string>.Empty),
                new(high.Middlewares.TryGetValue(name, out var highValue) ? highValue : contract.CreateDefaults(), highMiddleware.TryGetValue(name, out var b) ? b.ToImmutable() : ImmutableArray<string>.Empty),
                configPath + ".middlewares[" + name + "]", resetLocation);
            values[name] = composed.Value;
            foreach (var local in composed.Resets) resets.Add(MiddlewarePointer(name) + local);
        }
        return new(new ComposedRunValue(owner, values.ToImmutable()), resets.ToImmutable());
    }

    internal override object Resolve(object definition, IReadOnlyList<ComponentLayer> layers)
    {
        var settings = (ComposedHarnessConfig)definition;
        object? owner = settings.OwnerConfig;
        var split = layers.Select(layer => (Layer: layer, Value: (ComposedRunValue)layer.Patch.Value, Resets: SplitResets(layer.Patch.Resets, layer.ResetLocation))).ToArray();
        if (_owner is not null)
            owner = _owner.Resolve(settings.OwnerConfig!, [.. split.Select(item => new ComponentLayer(
                new(item.Value.Owner ?? _owner.CreateDefaults(), item.Resets.Owner), item.Layer.Path, item.Layer.ResetPrefix, item.Layer.ResetLocation))]);
        var values = settings.MiddlewareConfigs.ToBuilder();
        foreach (var definitionEntry in _middleware)
        {
            var name = definitionEntry.Identity; var contract = definitionEntry.Contract;
            var own = new List<ComponentLayer>();
            foreach (var item in split)
            {
                var has = item.Value.Middlewares.TryGetValue(name, out var value);
                var resets = item.Resets.Middleware.TryGetValue(name, out var list) ? list.ToImmutable() : ImmutableArray<string>.Empty;
                if (!has && resets.IsEmpty) continue;
                own.Add(new ComponentLayer(new(value ?? contract.CreateDefaults(), resets), item.Layer.Path + ".middlewares[" + name + "]",
                    MiddlewarePointer(name), item.Layer.ResetLocation));
            }
            if (own.Count > 0) values[name] = contract.Resolve(settings.MiddlewareConfigs[name], own);
        }
        return new ComposedHarnessConfig(owner, values.ToImmutable());
    }
}
