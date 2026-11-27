using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent;

/// <summary>Generated config contract associated with a component identity.</summary>
public sealed record ConfigDefinition(string Identity, Type ComponentType, ConfigContract Contract);

internal sealed record ComposedHarnessConfig(object? OwnerConfig, ImmutableDictionary<string, object> MiddlewareConfigs);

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
        properties.Add("middlewares", new ConfigSchema(ConfigKind.MiddlewareList, false, false,
            _byName.ToDictionary(pair => pair.Key, pair => pair.Value.Contract.Schema, StringComparer.Ordinal)));
        _schema = new(ConfigKind.Object, false, false, properties);
    }

    public override Type ConfigurationType => _owner?.ConfigurationType ?? typeof(ComposedHarnessConfig);
    public override ConfigSchema Schema => _schema;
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

    public override object CreateHandle(object agentToken, string owner, object value) =>
        _owner is null ? value : _owner.CreateHandle(agentToken, owner, ((ComposedHarnessConfig)value).OwnerConfig!);
}
