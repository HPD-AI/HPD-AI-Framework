using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HPD.Agent.Middleware;

namespace HPD.Agent;

/// <summary>A component's configuration: agent-level defaults and the effective value for each run.</summary>
public interface IConfig<out T> where T : class
{
    /// <summary>Gets the agent-level configuration, for use where no run exists.</summary>
    T AgentDefaults { get; }

    /// <summary>Gets the effective configuration for the run that owns <paramref name="context"/>.</summary>
    T For(IConfigContext context);

    /// <summary>Gets the effective configuration of another middleware in the same scope.</summary>
    TConfig Middleware<TConfig>(IConfigContext context, string identity) where TConfig : class;
}

/// <summary>A context that carries the configuration captured for its run.</summary>
public interface IConfigContext
{
    /// <summary>Gets the runtime-owned configuration binding; callers cannot manufacture bindings.</summary>
    ConfigBinding? ComponentConfig { get; }
}

public sealed class ConfigBinding
{
    internal ConfigBinding(HarnessExecutionConfiguration execution, string? owner)
        => (Execution, Owner) = (execution, owner);
    internal HarnessExecutionConfiguration Execution { get; }
    /// <summary>The owning harness, or null for agent-level hook contexts.</summary>
    internal string? Owner { get; }

    /// <summary>Gets the harness-owned configuration, unwrapping composed middleware configuration.</summary>
    internal T? GetOwnerConfig<T>() where T : class =>
        Owner is not null && Execution.Values.TryGetValue(Owner, out var value)
            ? value as T ?? (value as ComposedHarnessConfig)?.OwnerConfig as T
            : null;

    /// <summary>Gets the effective configuration of a middleware declared by the owning harness.</summary>
    public T GetMiddlewareConfig<T>(string identity) where T : class =>
        Execution.GetHarnessMiddleware<T>(Owner ?? throw ConfigContract.Error("HarnessConfigurationUnbound", "harnesses",
            "This context does not belong to a harness."), identity);
}

/// <summary>Reads declared middleware configuration from a harness execution context.</summary>
public static class ConfigContextExtensions
{
    /// <summary>
    /// Gets a harness's settings as they are for this run, for middleware that goes with the harness and is not bound to it. Null when the agent does not have the harness, or its settings are of another type.
    /// </summary>
    /// <param name="context">The hook's context.</param>
    /// <param name="harness">The harness's identity, <c>assembly:namespace:type</c>.</param>
    public static T? GetHarnessConfig<T>(this IConfigContext context, string harness) where T : class
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.ComponentConfig?.Execution.ForOwner(harness).GetOwnerConfig<T>();
    }

    /// <summary>Gets the effective configuration of a middleware declared by the owning harness.</summary>
    public static T GetMiddlewareConfig<T>(this IConfigContext context, string identity) where T : class
    {
        ArgumentNullException.ThrowIfNull(context);
        return (context.ComponentConfig
            ?? throw ConfigContract.Error("HarnessConfigurationUnbound", "harnesses", "No execution configuration binding is available."))
            .GetMiddlewareConfig<T>(identity);
    }
}


public interface IConfigValidator { void Validate(); }

/// <summary>Portable per-run configuration patch for one named component.</summary>
public abstract class RunOverride
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";
    [JsonPropertyName("config")]
    public JsonElement? Config { get; set; }
    [JsonPropertyName("resets")]
    public List<string>? Resets { get; set; }
    internal IReadOnlyDictionary<string, HPD.Serialization.HpdConfigSourceLocation>? SourceLocations { get; set; }
    private protected T CopyTo<T>(T target) where T : RunOverride
    {
        target.Name = Name; target.Config = Config?.Clone(); target.Resets = Resets?.ToList(); target.SourceLocations = SourceLocations;
        return target;
    }
}

/// <summary>Per-run configuration patch for a tool harness.</summary>
public sealed class HarnessRunOverride : RunOverride
{
    internal HarnessRunOverride Capture() => CopyTo(new HarnessRunOverride());
}

/// <summary>Per-run configuration patch for a global middleware.</summary>
public sealed class MiddlewareRunOverride : RunOverride
{
    internal MiddlewareRunOverride Capture() => CopyTo(new MiddlewareRunOverride());
}

public static class MiddlewareRunOverridesExtensions
{
    public static MiddlewareRunOverrideSelection<T> For<T>(this List<MiddlewareRunOverride> overrides) where T : IAgentMiddleware
        => new(overrides);
}

public readonly struct MiddlewareRunOverrideSelection<T>(List<MiddlewareRunOverride> overrides) where T : IAgentMiddleware
{
    /// <summary>Adds the run members <paramref name="config"/> sets (and the reset pointers, relative to the config) as this middleware's run entry.</summary>
    public void Override<TConfig>(TConfig config, params string[] resets) where TConfig : class, ISettings<TConfig>
    {
        ArgumentNullException.ThrowIfNull(config);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(T).Assembly.ManifestModule.ModuleHandle);
        var definition = AgentGeneratedRegistry.Snapshot().Middlewares
            .SingleOrDefault(value => value.MiddlewareType == typeof(T))?.Config
            ?? throw ConfigContract.Error("MiddlewareNotRegistered", "middlewares", $"Middleware '{typeof(T)}' has no generated configuration.");
        if (definition.Contract.ConfigurationType != typeof(TConfig))
            throw ConfigContract.Error("MiddlewareConfigTypeMismatch", "middlewares", "Override configuration does not belong to the middleware.");
        if (overrides.Any(item => item.Name == definition.Identity))
            throw ConfigContract.Error("DuplicateMiddleware", "middlewares", "Duplicate middleware override.");
        definition.Contract.ValidateRunValue(config, $"middlewares[{definition.Identity}].config");
        var patch = Settings.ToJson(config);
        overrides.Add(new MiddlewareRunOverride
        {
            Name = definition.Identity,
            Config = patch.EnumerateObject().Any() ? patch : null,
            Resets = resets.Length > 0 ? resets.ToList() : null
        });
    }
}

public static class HarnessRunOverridesExtensions
{
    public static HarnessRunOverrideSelection<T> For<T>(this List<HarnessRunOverride> overrides) where T : class
        => new(overrides);
}

public readonly struct HarnessRunOverrideSelection<T>(List<HarnessRunOverride> overrides) where T : class
{
    /// <summary>Adds the run members <paramref name="config"/> sets (and the reset pointers, relative to the harness config) to this harness's run entry.</summary>
    public void Override<TConfig>(TConfig config, params string[] resets) where TConfig : class, ISettings<TConfig>
    {
        ArgumentNullException.ThrowIfNull(config);
        var factory = HarnessOverrideSelection.ResolveHarness<T>();
        if (factory.Configuration?.ConfigurationType != typeof(TConfig))
            throw ConfigContract.Error("HarnessConfigTypeMismatch", "harnesses",
                $"Override configuration does not belong to harness '{typeof(T)}'.");
        factory.Configuration.ValidateRunValue(config, $"harnesses[{factory.ActivationIdentity}].config");
        var entry = HarnessOverrideSelection.GetOrCreate(overrides, factory.ActivationIdentity);
        var root = HarnessOverrideSelection.ReadPatch(entry);
        var patch = Settings.ToJson(config);
        foreach (var property in patch.EnumerateObject())
        {
            if (root.ContainsKey(property.Name))
                throw ConfigContract.Error("DuplicateHarness", "harnesses", "Duplicate harness override field.");
            root[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
        entry.Config = JsonSerializer.SerializeToElement(root, HPDJsonContext.Default.JsonObject);
        if (resets.Length > 0) (entry.Resets ??= []).AddRange(resets);
    }

    public HarnessMiddlewareOverrideSelection<T, TMiddleware> Middleware<TMiddleware>()
        where TMiddleware : IToolHarnessMiddleware => new(overrides);
}

public readonly struct HarnessMiddlewareOverrideSelection<THarness, TMiddleware>(List<HarnessRunOverride> overrides)
    where THarness : class where TMiddleware : IToolHarnessMiddleware
{
    /// <summary>Adds the run members <paramref name="config"/> sets (and reset pointers relative to the middleware config) to this harness's entry for the middleware.</summary>
    public void Override<TConfig>(TConfig config, params string[] resets) where TConfig : class, ISettings<TConfig>
    {
        ArgumentNullException.ThrowIfNull(config);
        var factory = HarnessOverrideSelection.ResolveHarness<THarness>();
        var matches = (factory.Middleware ?? []).Concat(factory.EagerMiddleware ?? [])
            .Where(item => item.MiddlewareType == typeof(TMiddleware) && item.Config is not null).ToArray();
        if (matches.Length != 1)
            throw ConfigContract.Error("MiddlewareNotDeclared", "harnesses", "Middleware has no unique generated configuration definition in this harness.");
        var definition = matches[0].Config!;
        if (definition.Contract.ConfigurationType != typeof(TConfig))
            throw ConfigContract.Error("MiddlewareConfigTypeMismatch", "harnesses", "Override configuration does not belong to the middleware.");
        definition.Contract.ValidateRunValue(config, $"harnesses[{factory.ActivationIdentity}].config.middlewares[{definition.Identity}]");
        var entry = HarnessOverrideSelection.GetOrCreate(overrides, factory.ActivationIdentity);
        var root = HarnessOverrideSelection.ReadPatch(entry);
        var patch = Settings.ToJson(config);
        if (!patch.EnumerateObject().Any())
        {
            AddResets(entry, definition, resets);
            return;
        }
        if (root["middlewares"] is not JsonArray middleware)
        {
            if (root.ContainsKey("middlewares"))
                throw ConfigContract.Error("override_invalid_type", "harnesses", "Expected middleware entries.");
            root["middlewares"] = middleware = new JsonArray();
        }
        if (middleware.OfType<JsonObject>().Any(item => string.Equals(item["name"]?.GetValue<string>(), definition.Identity, StringComparison.Ordinal)))
            throw ConfigContract.Error("DuplicateMiddleware", "harnesses", "Duplicate middleware override.");
        middleware.Add((JsonNode)new JsonObject { ["name"] = definition.Identity, ["config"] = JsonNode.Parse(patch.GetRawText()) });
        entry.Config = JsonSerializer.SerializeToElement(root, HPDJsonContext.Default.JsonObject);
        AddResets(entry, definition, resets);
    }

    private static void AddResets(HarnessRunOverride entry, ConfigDefinition definition, string[] resets)
    {
        var prefix = ComposedHarnessConfigurationContract.MiddlewarePointer(definition.Identity);
        foreach (var reset in resets)
        {
            if (string.IsNullOrEmpty(reset) || reset[0] != '/')
                throw ConfigContract.Error("override_reset_invalid", "harnesses", "Middleware reset must be a non-root JSON pointer.");
            (entry.Resets ??= []).Add(prefix + reset);
        }
    }
}

internal static class HarnessOverrideSelection
{
    internal static ToolHarnessFactory ResolveHarness<T>() where T : class
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(T).Assembly.ManifestModule.ModuleHandle);
        var factory = AgentGeneratedRegistry.Snapshot().ToolHarnesses.SingleOrDefault(value => value.ToolHarnessType == typeof(T))
            ?? throw ConfigContract.Error("HarnessNotRegistered", "harnesses", $"Harness '{typeof(T)}' has no generated registration.");
        // The registry holds the harness as generated; its middleware settings are composed into the contract the runtime uses.
        return factory with { Configuration = ComposedHarnessConfigurationContract.For(factory) };
    }

    internal static HarnessRunOverride GetOrCreate(List<HarnessRunOverride> overrides, string identity)
    {
        var matches = overrides.Where(item => item.Name == identity).ToArray();
        if (matches.Length > 1)
            throw ConfigContract.Error("DuplicateHarness", "harnesses", "Duplicate harness override.");
        if (matches.Length == 1) return matches[0];
        var result = new HarnessRunOverride { Name = identity };
        overrides.Add(result);
        return result;
    }

    internal static JsonObject ReadPatch(HarnessRunOverride entry) => entry.Config is not { } config
        ? new JsonObject()
        : JsonNode.Parse(config.GetRawText()) as JsonObject
            ?? throw ConfigContract.Error("override_invalid_type", "harnesses", "Expected an object patch.");
}

/// <summary>One component's run patch: the settings a run entry sets and the reset pointers it carries, both relative to the component's config.</summary>
internal sealed record RunPatch(object Value, ImmutableArray<string> Resets)
{
    internal static ImmutableArray<string> Pointers(IEnumerable<string>? resets) => resets is null ? ImmutableArray<string>.Empty : [.. resets];
}

/// <summary>One run layer of a component: its patch and where errors say it was found.</summary>
/// <param name="Patch">The layer's settings and resets.</param>
/// <param name="Path">The path of the layer's config object (<c>harnesses[0].config</c>).</param>
/// <param name="ResetPrefix">The text errors put before a reset pointer so it reads as the entry's own pointer.</param>
/// <param name="ResetLocation">Where errors say a reset was found (<c>harnesses[0].resets</c>).</param>
internal readonly record struct ComponentLayer(RunPatch Patch, string Path, string ResetPrefix, string ResetLocation);

/// <summary>
/// Generated data-only contract used by every configuration entry point. The configuration type is an <c>[AgentConfig]</c> record, so the
/// contract reads, writes, layers and resets it through the same generic settings code every other setting uses.
/// </summary>
public abstract class ConfigContract
{
    public abstract Type ConfigurationType { get; }
    /// <summary>Gets the wire schema, with each member's <c>x-runSettable</c> and <c>x-combine</c> flags.</summary>
    public abstract JsonObject Schema { get; }
    /// <summary>Gets whether any declared setting supports execution-scoped overrides.</summary>
    public abstract bool SupportsRunOverrides { get; }
    /// <summary>Gets whether the generated contract installs a configuration validator.</summary>
    public virtual bool HasValidator => false;
    public abstract object CreateDefaults();
    public abstract JsonElement Encode(object value);
    public abstract object Decode(JsonElement json, string path = "config");
    public abstract object CreateHandle(object agentToken, string owner, object defaults);
    internal virtual object CreateMiddlewareHandle(object agentToken, string identity, object defaults) =>
        throw new NotSupportedException("Only a generated component contract can create a middleware handle.");
    internal virtual object CreateHarnessMiddlewareHandle(object agentToken, string harness, string identity, object defaults) =>
        throw new NotSupportedException("Only a generated component contract can create a middleware handle.");
    public virtual void Validate(object value) { }

    /// <summary>Refuses a value that sets a definition-only member.</summary>
    internal abstract void ValidateRunValue(object value, string path);
    /// <summary>Returns whether any member of the value is set.</summary>
    internal abstract bool AnySet(object value);
    /// <summary>Reads a run entry's settings strictly (a definition-only member is refused) with its resets.</summary>
    internal abstract RunPatch ReadPatch(JsonElement? config, IReadOnlyList<string>? resets, string configPath, string resetLocation);
    /// <summary>Writes a patch as the entry's config and resets; the config is null when it sets nothing.</summary>
    internal abstract (JsonElement? Config, List<string>? Resets) WritePatch(RunPatch patch);
    /// <summary>Stacks <paramref name="higher"/> over <paramref name="lower"/> into one patch that resolves the same way.</summary>
    internal abstract RunPatch Compose(RunPatch lower, RunPatch higher, string configPath, string resetLocation);
    /// <summary>The effective value: the agent-level value layered with each run layer in order.</summary>
    internal abstract object Resolve(object definition, IReadOnlyList<ComponentLayer> layers);

    internal static AgentRunConfigurationException Error(string code, string path, string message)
        => new(code, path, message);
}

public sealed class ConfigContract<T>(Action<T>? validate = null) : ConfigContract where T : class, ISettings<T>, new()
{
    public override Type ConfigurationType => typeof(T);
    public override JsonObject Schema => Settings.JsonSchema<T>();
    public override bool SupportsRunOverrides => T.Members.Any(static member => member.RunSettable);
    public override bool HasValidator => validate is not null;
    public override object CreateDefaults() => new T();
    public override JsonElement Encode(object value)
    {
        if (value.GetType() != typeof(T)) throw Error("HarnessConfigTypeMismatch", "config", "Configuration must have its exact generated settings type.");
        return Settings.ToJson((T)value);
    }
    public override object Decode(JsonElement json, string path = "config") => Settings.FromJson<T>(json, path);
    public override void Validate(object value)
    {
        if (value is not T typed) throw Error("HarnessConfigTypeMismatch", "config", "Configuration must have its exact generated settings type.");
        validate?.Invoke(typed);
    }
    public override object CreateHandle(object agentToken, string owner, object value)
        => new ConfigHandle<T>(agentToken, owner, (T)value);
    internal override object CreateMiddlewareHandle(object agentToken, string identity, object value)
        => new MiddlewareConfigHandle<T>(agentToken, identity, (T)value);
    internal override object CreateHarnessMiddlewareHandle(object agentToken, string harness, string identity, object value)
        => new HarnessMiddlewareConfigHandle<T>(agentToken, harness, identity, (T)value);

    internal override void ValidateRunValue(object value, string path)
        => Settings.ValidateRun((T)value, path);
    internal override bool AnySet(object value) => Settings.AnySet((T)value);
    internal override RunPatch ReadPatch(JsonElement? config, IReadOnlyList<string>? resets, string configPath, string resetLocation)
        => new(config is { } json ? Settings.FromJson<T>(json, configPath, run: true) : new T(), RunPatch.Pointers(resets));
    internal override (JsonElement? Config, List<string>? Resets) WritePatch(RunPatch patch)
        => (Settings.AnySet((T)patch.Value) ? Settings.ToJson((T)patch.Value) : null, patch.Resets.IsDefaultOrEmpty ? null : [.. patch.Resets]);
    internal override RunPatch Compose(RunPatch lower, RunPatch higher, string configPath, string resetLocation)
    {
        var (value, resets) = Settings.Compose((T)lower.Value, lower.Resets, (T)higher.Value, higher.Resets, configPath, "", resetLocation);
        return new(value, resets);
    }
    internal override object Resolve(object definition, IReadOnlyList<ComponentLayer> layers)
        => Settings.Resolve((T)definition, layers.Select(static layer =>
            new SettingsLayer<T>((T)layer.Patch.Value, layer.Patch.Resets, layer.Path, layer.ResetPrefix, layer.ResetLocation)));
}

/// <summary>Shared run-binding resolution for every configuration handle.</summary>
internal abstract class ConfigHandleBase(object token)
{
    private protected HarnessExecutionConfiguration Resolve(IConfigContext context, string? owner = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var binding = context.ComponentConfig
            ?? throw ConfigContract.Error("HarnessConfigurationUnbound", "harnesses", "No execution configuration binding is available.");
        if (!ReferenceEquals(token, binding.Execution.AgentToken) ||
            owner is not null && binding.Owner is not null && binding.Owner != owner)
            throw ConfigContract.Error("HarnessConfigurationOwnerMismatch", "harnesses", "The configuration handle belongs to another agent or owner.");
        return binding.Execution;
    }
}

/// <summary>Configuration handle of a tool harness.</summary>
internal sealed class ConfigHandle<T>(object token, string owner, T defaults) : ConfigHandleBase(token), IConfig<T> where T : class
{
    public T AgentDefaults => defaults;
    public T For(IConfigContext context) =>
        Resolve(context, owner).ForOwner(owner).GetOwnerConfig<T>()
            ?? throw ConfigContract.Error("HarnessConfigurationUnbound", "harnesses", "Owner configuration is unavailable.");
    public TConfig Middleware<TConfig>(IConfigContext context, string identity) where TConfig : class =>
        Resolve(context, owner).GetHarnessMiddleware<TConfig>(owner, identity);
}

/// <summary>Configuration handle of a middleware declared by a harness.</summary>
internal sealed class HarnessMiddlewareConfigHandle<T>(object token, string harness, string identity, T defaults)
    : ConfigHandleBase(token), IConfig<T> where T : class
{
    public T AgentDefaults => defaults;
    public T For(IConfigContext context) => Resolve(context, harness).GetHarnessMiddleware<T>(harness, identity);
    public TConfig Middleware<TConfig>(IConfigContext context, string sibling) where TConfig : class =>
        Resolve(context, harness).GetHarnessMiddleware<TConfig>(harness, sibling);
}

/// <summary>Configuration handle of a global middleware.</summary>
internal sealed class MiddlewareConfigHandle<T>(object token, string identity, T defaults) : ConfigHandleBase(token), IConfig<T> where T : class
{
    public T AgentDefaults => defaults;
    public T For(IConfigContext context) => Resolve(context).GetMiddleware<T>(identity);
    public TConfig Middleware<TConfig>(IConfigContext context, string other) where TConfig : class =>
        Resolve(context).GetMiddleware<TConfig>(other);
}

internal sealed record HarnessExecutionConfiguration(object AgentToken, ImmutableDictionary<string, object> Values)
{
    /// <summary>Effective configuration of each global middleware, by identity.</summary>
    internal ImmutableDictionary<string, object> Middlewares { get; init; } = ImmutableDictionary<string, object>.Empty.WithComparers(StringComparer.Ordinal);
    /// <summary>Agent-level configuration of each harness, by owner, for harness-middleware defaults.</summary>
    internal ImmutableDictionary<string, object> AgentValues { get; init; } = ImmutableDictionary<string, object>.Empty.WithComparers(StringComparer.Ordinal);

    internal ConfigBinding ForOwner(string? owner) => new(this, owner);

    internal T GetHarnessMiddleware<T>(string harness, string identity) where T : class
    {
        ArgumentException.ThrowIfNullOrEmpty(identity);
        return Values.TryGetValue(harness, out var value) && value is ComposedHarnessConfig composed &&
               composed.MiddlewareConfigs.TryGetValue(identity, out var config) && config is T typed
            ? typed
            : throw ConfigContract.Error("MiddlewareNotDeclared", "harnesses",
                $"Harness '{harness}' has no effective middleware configuration '{identity}' of type '{typeof(T)}'.");
    }

    internal T GetMiddleware<T>(string identity) where T : class
    {
        ArgumentException.ThrowIfNullOrEmpty(identity);
        return Middlewares.TryGetValue(identity, out var value) && value is T typed
            ? typed
            : throw ConfigContract.Error("MiddlewareNotDeclared", "middlewares",
                $"Middleware '{identity}' has no effective configuration of type '{typeof(T)}'.");
    }
}

internal sealed record MiddlewareConfigurationEntry(ConfigDefinition Definition, object AgentDefaults, object Handle);

internal sealed record HarnessConfigurationEntry(ToolHarnessFactory Factory, object AgentDefaults, object Handle);

internal sealed class HarnessConfigurationCatalog(object token)
{
    private readonly Dictionary<string, HarnessConfigurationEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MiddlewareConfigurationEntry> _middlewares = new(StringComparer.Ordinal);
    private readonly List<ToolHarnessFactory> _suppliedOwners = [];

    /// <summary>Binds a global middleware's agent-level configuration and returns its handle.</summary>
    internal object BindMiddleware(ConfigDefinition definition, JsonElement? document, object? configured, string path)
    {
        if (_middlewares.TryGetValue(definition.Identity, out var existing))
        {
            if (document is not null || configured is not null)
                throw ConfigContract.Error("DuplicateMiddleware", path, $"Middleware '{definition.Identity}' is configured more than once.");
            return existing.Handle;
        }
        try
        {
            var contract = definition.Contract;
            var defaults = configured is not null ? Normalize(contract, configured)
                : document is { } json ? contract.Decode(json, path + ".config") : contract.CreateDefaults();
            contract.Validate(defaults);
            var handle = contract.CreateMiddlewareHandle(token, definition.Identity, defaults);
            _middlewares.Add(definition.Identity, new(definition, defaults, handle));
            return handle;
        }
        catch (AgentRunConfigurationException ex) { throw HarnessConfigurationDiagnostics.At(ex, path, null); }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {
            throw HarnessConfigurationDiagnostics.At(new AgentRunConfigurationException("override_invalid_value", "config",
                "Configuration does not match the generated contract.", innerException: ex), path, null);
        }
    }

    private static object Normalize(ConfigContract contract, object configured)
    {
        if (configured.GetType() != contract.ConfigurationType)
            throw ConfigContract.Error("HarnessConfigTypeMismatch", "config", "Configuration must have its exact generated settings type.");
        return configured;
    }

    internal HarnessConfigurationEntry Bind(ToolHarnessFactory factory, JsonElement? document, object? configured, ToolHarnessReference? source = null)
    {
        var path = source?.SourcePath ?? "toolHarnesses[" + factory.Name + "]";
        try { return BindCore(factory, document, configured, path); }
        catch (AgentRunConfigurationException ex) { throw HarnessConfigurationDiagnostics.At(ex, source?.SourcePath ?? "toolHarnesses[" + factory.Name + "]", source?.SourceLocations); }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {
            throw HarnessConfigurationDiagnostics.At(new AgentRunConfigurationException(
                "override_invalid_value",
                "config",
                "Configuration does not match the generated settings contract.",
                innerException: ex), path, source?.SourceLocations);
        }
    }
    private HarnessConfigurationEntry BindCore(ToolHarnessFactory factory, JsonElement? document, object? configured, string path)
    {
        if (_entries.TryGetValue(factory.ActivationIdentity, out var existing)) return existing;
        var contract = factory.Configuration!;
        var defaults = configured is not null ? Normalize(contract, configured)
            : document is { } json ? contract.Decode(json, path + ".config") : contract.CreateDefaults();
        contract.Validate(defaults);
        var entry = new HarnessConfigurationEntry(factory, defaults, contract.CreateHandle(token, factory.ActivationIdentity, defaults));
        _entries.Add(factory.ActivationIdentity, entry);
        return entry;
    }

    internal void MarkSupplied(ToolHarnessFactory factory)
    {
        if (!_suppliedOwners.Any(owner => owner.ActivationIdentity == factory.ActivationIdentity))
            _suppliedOwners.Add(factory);
    }

    internal HarnessExecutionConfiguration Capture(
        List<HarnessRunOverride> overrides,
        IReadOnlyList<List<HarnessRunOverride>>? inheritedLayers = null,
        string currentPath = "harnesses",
        List<MiddlewareRunOverride>? middlewareOverrides = null)
    {
        var harnesses = CaptureHarnesses(overrides, inheritedLayers, currentPath);
        return harnesses with
        {
            Middlewares = CaptureMiddlewares(middlewareOverrides ?? []),
            AgentValues = _entries.ToImmutableDictionary(static pair => pair.Key, static pair => pair.Value.AgentDefaults, StringComparer.Ordinal)
        };
    }

    private ImmutableDictionary<string, object> CaptureMiddlewares(List<MiddlewareRunOverride> overrides)
    {
        var values = _middlewares.ToImmutableDictionary(static pair => pair.Key, static pair => pair.Value.AgentDefaults, StringComparer.Ordinal).ToBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < overrides.Count; index++)
        {
            var input = overrides[index];
            var path = $"middlewares[{index}]";
            if (!_middlewares.TryGetValue(input.Name, out var entry))
                throw ConfigContract.Error("MiddlewareNotRegistered", path + ".name", "Middleware name is unknown or has no configuration in this agent.");
            if (!seen.Add(input.Name))
                throw ConfigContract.Error("DuplicateMiddleware", path + ".name", "Duplicate middleware override.");
            try
            {
                var contract = entry.Definition.Contract;
                var layer = new ComponentLayer(contract.ReadPatch(input.Config, input.Resets, path + ".config", path + ".resets"),
                    path + ".config", "", path + ".resets");
                var value = contract.Resolve(entry.AgentDefaults, [layer]);
                contract.Validate(value);
                values[input.Name] = value;
            }
            catch (AgentRunConfigurationException ex)
            {
                throw HarnessConfigurationDiagnostics.At(ex, path, input.SourceLocations);
            }
        }
        return values.ToImmutable();
    }

    private HarnessExecutionConfiguration CaptureHarnesses(
        List<HarnessRunOverride> overrides,
        IReadOnlyList<List<HarnessRunOverride>>? inheritedLayers,
        string currentPath)
    {
        var values = _entries.ToImmutableDictionary(
            static pair => pair.Key,
            static pair => pair.Value.AgentDefaults,
            StringComparer.Ordinal).ToBuilder();
        var layers = inheritedLayers?
            .Select(static layer => layer.ToList())
            .ToList() ?? [];
        if (overrides.Count > 0)
            layers.Add(overrides);

        // Every layer of a harness is read first; the harness's effective value is then the agent's layered with them in order.
        var byOwner = new Dictionary<string, List<(ComponentLayer Layer, string Path, HarnessRunOverride Input)>>(StringComparer.Ordinal);
        for (var layerIndex = 0; layerIndex < layers.Count; layerIndex++)
        {
            var layer = layers[layerIndex];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < layer.Count; index++)
            {
                var input = layer[index];
                var pathRoot = currentPath;
                if (inheritedLayers is not null && layerIndex < inheritedLayers.Count)
                {
                    var prefix = currentPath.EndsWith(".harnesses", StringComparison.Ordinal)
                        ? currentPath[..^".harnesses".Length]
                        : null;
                    pathRoot = string.IsNullOrEmpty(prefix)
                        ? $"harnessOverrideLayers[{layerIndex}].harnesses"
                        : $"{prefix}.harnessOverrideLayers[{layerIndex}].harnesses";
                }
                var path = $"{pathRoot}[{index}]";
                var matches = _entries.Values.Where(entry =>
                    entry.Factory.ActivationIdentity == input.Name || entry.Factory.Name == input.Name).ToArray();
                var suppliedMatches = _suppliedOwners.Where(owner =>
                    owner.ActivationIdentity == input.Name || owner.Name == input.Name).ToArray();
                if (matches.Length + suppliedMatches.Length != 1)
                    throw ConfigContract.Error("HarnessNotRegistered", path + ".name",
                        "Harness name is unknown or ambiguous in this agent.");
                if (suppliedMatches.Length == 1)
                    throw ConfigContract.Error(
                        "HarnessRunOverrideNotSupported",
                        path + ".name",
                        "A caller-supplied harness cannot receive a framework-generated run override.");

                var entry = matches[0];
                var owner = entry.Factory.ActivationIdentity;
                if (!seen.Add(owner))
                    throw ConfigContract.Error("DuplicateHarness", path + ".name",
                        "Duplicate harness override.");

                try
                {
                    var patch = entry.Factory.Configuration!.ReadPatch(input.Config, input.Resets, path + ".config", path + ".resets");
                    if (!byOwner.TryGetValue(owner, out var list)) byOwner[owner] = list = [];
                    list.Add((new ComponentLayer(patch, path + ".config", "", path + ".resets"), path, input));
                }
                catch (AgentRunConfigurationException ex)
                {
                    throw HarnessConfigurationDiagnostics.At(ex, path, input.SourceLocations);
                }
            }
        }
        foreach (var (owner, owned) in byOwner)
        {
            var entry = _entries[owner];
            try
            {
                var value = entry.Factory.Configuration!.Resolve(entry.AgentDefaults, [.. owned.Select(static item => item.Layer)]);
                entry.Factory.Configuration.Validate(value);
                values[owner] = value;
            }
            catch (AgentRunConfigurationException ex)
            {
                // A member error names the layer it came from by path; a validator error is placed under the last layer.
                var source = owned.LastOrDefault(item => ex.Path.StartsWith(item.Path, StringComparison.Ordinal));
                if (source.Input is null) source = owned[^1];
                throw HarnessConfigurationDiagnostics.At(ex, source.Path, source.Input!.SourceLocations);
            }
        }
        return new(token, values.ToImmutable());
    }
}

internal static class HarnessConfigurationDiagnostics
{
    internal static AgentRunConfigurationException At(AgentRunConfigurationException error, string root,
        IReadOnlyDictionary<string, HPD.Serialization.HpdConfigSourceLocation>? locations)
    {
        var path = error.Path == "config" || error.Path.StartsWith("config.", StringComparison.Ordinal)
            ? root + "." + error.Path : error.Path;
        HPD.Serialization.HpdConfigSourceLocation? location = null;
        if (locations is not null)
        {
            var lookup = path;
            while (!locations.TryGetValue(lookup, out location))
            {
                var separator = lookup.LastIndexOf('.');
                if (separator < 0) break;
                lookup = lookup[..separator];
            }
        }
        return new(error.Code, path, error.Message, error.ProviderKey, error.ExpectedType, error.ActualType,
            location?.Line, location?.Column, error);
    }
}
