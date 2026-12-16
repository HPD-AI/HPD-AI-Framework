using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HPD.Agent.Middleware;

namespace HPD.Agent;

/// <summary>How two override layers combine the value of one run-overridable setting.</summary>
public enum Combine
{
    /// <summary>The higher layer's value replaces the lower one; nested records merge member by member.</summary>
    Replace,
    /// <summary>The higher layer's items follow the lower layer's; strings are joined by a newline.</summary>
    Append,
    /// <summary>The higher layer gives the whole list and must keep every item of the lower one.</summary>
    Narrow,
    /// <summary>The higher layer gives the whole list and every item must be in the lower one.</summary>
    Subset
}

/// <summary>
/// Marks the property of a family configuration that selects the provider (its type exposes a <c>Key</c>). A run layer that gives
/// a provider whose key differs from the one beneath it starts the family fresh: the members marked <see cref="ProviderBoundAttribute"/>
/// beneath that layer are dropped, not carried to the new provider. A layer that gives no provider keeps the effective one.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SelectsProviderAttribute : Attribute;

/// <summary>
/// Marks a member that belongs to the provider the family selects (its endpoint, headers and provider-owned payloads).
/// The generated layering drops it when a layer switches the provider; see <see cref="SelectsProviderAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ProviderBoundAttribute : Attribute;

/// <summary>Allows this setting (or complete immutable section) to vary per execution.</summary>
/// <param name="combine">How two layers combine this setting's value.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class RunOverridableAttribute(Combine combine = Combine.Replace) : Attribute
{
    /// <summary>Gets how two layers combine this setting's value.</summary>
    public Combine Combine { get; } = combine;
}

/// <summary>
/// Marks an immutable record that a run replaces as a whole, never member by member. For settings whose parts only make sense
/// together, such as a policy with polymorphic triggers. The record is read and written through System.Text.Json, so it must be
/// listed in the assembly's JSON context, and the generator does not walk its members.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class WholeValueAttribute : Attribute;

/// <summary>
/// Marks a run member that a parent may pass to its descendants. The generator emits <c>SubAgentRunDefaults</c> from every marked
/// member, with its layering, JSON reader and writer, and JSON schema, so a descendant default is declared once, on the run member.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DescendantDefaultAttribute : Attribute;

/// <summary>
/// Marks a partial record whose members are one <see cref="OverrideValue{T}"/> per member of a family enum, all of one value enum.
/// The generator emits the members, <c>For</c>, <c>With</c>, the layering, the strict JSON reader, the writer and the schema, so a new
/// family is one enum member. The enum member may carry <see cref="FamilyDefaultAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class PerFamilyOverridesAttribute(Type familyEnum, Type valueEnum, object defaultValue) : Attribute
{
    /// <summary>Gets the value a family holds when no layer gives one and its enum member has no <see cref="FamilyDefaultAttribute"/>.</summary>
    public object DefaultValue { get; } = defaultValue;

    /// <summary>Gets the enum that lists the families.</summary>
    public Type FamilyEnum { get; } = familyEnum;

    /// <summary>Gets the enum of the value each family holds.</summary>
    public Type ValueEnum { get; } = valueEnum;
}

/// <summary>The value this family holds when no layer gives one, where it differs from the default of the record.</summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class FamilyDefaultAttribute(object value) : Attribute
{
    /// <summary>Gets the default value.</summary>
    public object Value { get; } = value;
}

/// <summary>Generated assembly evidence for a verified immutable configuration contract.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class GeneratedConfigContractAttribute(Type configurationType) : Attribute
{
    public Type ConfigurationType { get; } = configurationType;
}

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
    /// <summary>Gets the effective configuration of a middleware declared by the owning harness.</summary>
    public static T GetMiddlewareConfig<T>(this IConfigContext context, string identity) where T : class
    {
        ArgumentNullException.ThrowIfNull(context);
        return (context.ComponentConfig
            ?? throw ConfigContract.Error("HarnessConfigurationUnbound", "harnesses", "No execution configuration binding is available."))
            .GetMiddlewareConfig<T>(identity);
    }
}

public readonly struct OverrideValue<T>
{
    private readonly T _value;
    private OverrideValue(T value) => (_value, IsSpecified) = (value, true);
    public bool IsSpecified { get; }
    public T Value => IsSpecified ? _value : throw new InvalidOperationException("Override is omitted.");
    /// <summary>Gets the value when the layer gives one, otherwise <see langword="default"/>.</summary>
    public T? GetValueOrDefault() => IsSpecified ? _value : default;
    public static implicit operator OverrideValue<T>(T value) => new(value);
    /// <summary>Gives a value; unlike the implicit conversion, usable where <typeparamref name="T"/> is an interface.</summary>
    public static OverrideValue<T> Of(T value) => new(value);
}

public interface IConfigValidator { void Validate(); }

public interface IConfigOverrides
{
    Type ConfigurationType { get; }
    JsonElement ToJson();
}

/// <summary>The strict reader every generated <c>XxxOverrides</c> type provides.</summary>
public interface IConfigOverridesReader<TSelf> where TSelf : class, IConfigOverrides
{
    /// <summary>Reads one layer, refusing unknown, non-overridable, duplicate and mistyped members with their full path.</summary>
    static abstract TSelf FromJson(JsonElement json, string path);
}

/// <summary>Reads and writes a generated <c>XxxOverrides</c> type through its strict reader and <c>ToJson</c>.</summary>
public sealed class ConfigOverridesJsonConverter<T> : JsonConverter<T> where T : class, IConfigOverrides, IConfigOverridesReader<T>
{
    /// <inheritdoc />
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return T.FromJson(document.RootElement, "overrides");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => value.ToJson().WriteTo(writer);
}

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
    public void Override(IConfigOverrides config, params string[] resets)
    {
        ArgumentNullException.ThrowIfNull(config);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(T).Assembly.ManifestModule.ModuleHandle);
        var definition = AgentGeneratedRegistry.Snapshot().Middlewares
            .SingleOrDefault(value => value.MiddlewareType == typeof(T))?.Config
            ?? throw ConfigContract.Error("MiddlewareNotRegistered", "middlewares", $"Middleware '{typeof(T)}' has no generated configuration.");
        if (definition.Contract.ConfigurationType != config.ConfigurationType)
            throw ConfigContract.Error("MiddlewareConfigTypeMismatch", "middlewares", "Override contract does not belong to the middleware.");
        if (overrides.Any(item => item.Name == definition.Identity))
            throw ConfigContract.Error("DuplicateMiddleware", "middlewares", "Duplicate middleware override.");
        var patch = config.ToJson();
        overrides.Add(new MiddlewareRunOverride
        {
            Name = definition.Identity,
            Config = patch.ValueKind == JsonValueKind.Object && patch.EnumerateObject().Any() ? patch : null,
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
    public void Override(IConfigOverrides config, params string[] resets)
    {
        ArgumentNullException.ThrowIfNull(config);
        var factory = HarnessOverrideSelection.ResolveHarness<T>();
        if (factory.Configuration?.ConfigurationType != config.ConfigurationType)
            throw ConfigContract.Error("HarnessConfigTypeMismatch", "harnesses",
                $"Override contract does not belong to harness '{typeof(T)}'.");
        var entry = HarnessOverrideSelection.GetOrCreate(overrides, factory.ActivationIdentity);
        var root = HarnessOverrideSelection.ReadPatch(entry);
        var patch = config.ToJson();
        if (patch.ValueKind != JsonValueKind.Object)
            throw ConfigContract.Error("HarnessConfigInvalidType", "harnesses", "Expected an object patch.");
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
    public void Override(IConfigOverrides config, params string[] resets)
    {
        ArgumentNullException.ThrowIfNull(config);
        var factory = HarnessOverrideSelection.ResolveHarness<THarness>();
        var matches = (factory.Middleware ?? []).Concat(factory.EagerMiddleware ?? [])
            .Where(item => item.MiddlewareType == typeof(TMiddleware) && item.Config is not null).ToArray();
        if (matches.Length != 1)
            throw ConfigContract.Error("MiddlewareNotDeclared", "harnesses", "Middleware has no unique generated configuration definition in this harness.");
        var definition = matches[0].Config!;
        if (definition.Contract.ConfigurationType != config.ConfigurationType)
            throw ConfigContract.Error("MiddlewareConfigTypeMismatch", "harnesses", "Override contract does not belong to the middleware.");
        var entry = HarnessOverrideSelection.GetOrCreate(overrides, factory.ActivationIdentity);
        var root = HarnessOverrideSelection.ReadPatch(entry);
        var patch = config.ToJson();
        if (patch.ValueKind != JsonValueKind.Object)
            throw ConfigContract.Error("HarnessConfigInvalidType", "harnesses", "Expected an object patch.");
        if (!patch.EnumerateObject().Any())
        {
            AddResets(entry, definition, resets);
            return;
        }
        if (root["middlewares"] is not JsonArray middleware)
        {
            if (root.ContainsKey("middlewares"))
                throw ConfigContract.Error("HarnessConfigInvalidType", "harnesses", "Expected middleware entries.");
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
        var prefix = "/middlewares/" + definition.Identity.Replace("~", "~0").Replace("/", "~1");
        foreach (var reset in resets)
        {
            if (string.IsNullOrEmpty(reset) || reset[0] != '/')
                throw ConfigContract.Error("HarnessResetInvalid", "harnesses", "Middleware reset must be a non-root JSON pointer.");
            (entry.Resets ??= []).Add(prefix + reset);
        }
    }
}

internal static class HarnessOverrideSelection
{
    internal static ToolHarnessFactory ResolveHarness<T>() where T : class
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(T).Assembly.ManifestModule.ModuleHandle);
        return AgentGeneratedRegistry.Snapshot().ToolHarnesses.SingleOrDefault(value => value.ToolHarnessType == typeof(T))
            ?? throw ConfigContract.Error("HarnessNotRegistered", "harnesses", $"Harness '{typeof(T)}' has no generated registration.");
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
            ?? throw ConfigContract.Error("HarnessConfigInvalidType", "harnesses", "Expected an object patch.");
}

public enum ConfigKind { Scalar, Object, Array, Dictionary, Json, MiddlewareList }

/// <summary>Generated data-only contract used by every configuration entry point.</summary>
public sealed record ConfigSchema(ConfigKind Kind, bool Run, bool Nullable,
    IReadOnlyDictionary<string, ConfigSchema>? Properties = null, ConfigSchema? Element = null)
{
    internal bool FullyOverridable => Run || Kind == ConfigKind.Object &&
        Properties is { Count: > 0 } && Properties.Values.All(value => value.FullyOverridable);
    internal bool HasRunSettings => Run || Properties?.Values.Any(value => value.HasRunSettings) == true;
}

public abstract class ConfigContract
{
    public abstract Type ConfigurationType { get; }
    public abstract ConfigSchema Schema { get; }
    /// <summary>Gets whether any declared setting supports execution-scoped overrides.</summary>
    public bool SupportsRunOverrides => Schema.HasRunSettings;
    /// <summary>Gets whether the generated contract installs a configuration validator.</summary>
    public virtual bool HasValidator => false;
    public abstract object CreateDefaults();
    public abstract JsonElement Encode(object value);
    public abstract object Decode(JsonElement json);
    public abstract object CreateHandle(object agentToken, string owner, object defaults);
    internal virtual object CreateMiddlewareHandle(object agentToken, string identity, object defaults) =>
        throw new NotSupportedException("Only a generated component contract can create a middleware handle.");
    internal virtual object CreateHarnessMiddlewareHandle(object agentToken, string harness, string identity, object defaults) =>
        throw new NotSupportedException("Only a generated component contract can create a middleware handle.");
    public virtual void Validate(object value) { }

    internal JsonElement Merge(JsonElement baseline, JsonElement patch, bool run, string path)
    {
        var node = JsonNode.Parse(baseline.GetRawText());
        MergeNode(ref node, patch, Schema, run, path);
        return JsonSerializer.SerializeToElement(node, HPDJsonContext.Default.JsonNode);
    }

    private static void MergeNode(ref JsonNode? baseline, JsonElement patch, ConfigSchema schema, bool run, string path)
    {
        if (run && !schema.HasRunSettings)
            throw Error("HarnessRunOverrideNotSupported", path, "This setting is construction-only.");
        if (patch.ValueKind == JsonValueKind.Null)
        {
            if (!schema.Nullable) throw Error("HarnessConfigInvalidValue", path, "This setting cannot be null.");
            if (run && !schema.FullyOverridable) throw Error("HarnessRunOverrideNotSupported", path, "This section cannot be replaced per run.");
            baseline = null; return;
        }
        if (schema.Kind == ConfigKind.MiddlewareList)
        {
            MergeMiddlewareEntries(ref baseline, patch, schema, run, path);
            return;
        }
        if (schema.Kind == ConfigKind.Object)
        {
            if (patch.ValueKind != JsonValueKind.Object) throw Error("HarnessConfigInvalidType", path, "Expected an object.");
            var target = baseline as JsonObject ?? new JsonObject();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in patch.EnumerateObject())
            {
                var fieldPath = path + "." + property.Name;
                if (!seen.Add(property.Name)) throw Error("HarnessConfigDuplicateProperty", fieldPath, "Duplicate setting.");
                if (schema.Properties is null ||
                    !schema.Properties.TryGetValue(property.Name, out var childSchema))
                    throw Error("HarnessConfigUnknownProperty", fieldPath, "Unknown setting; names are case-sensitive.");
                var child = target[property.Name]?.DeepClone();
                MergeNode(ref child, property.Value, childSchema, run, fieldPath);
                target[property.Name] = child;
            }
            baseline = target;
        }
        else
        {
            if (schema.Kind == ConfigKind.Array && patch.ValueKind != JsonValueKind.Array ||
                schema.Kind == ConfigKind.Dictionary && patch.ValueKind != JsonValueKind.Object)
                throw Error("HarnessConfigInvalidType", path, "Invalid collection type.");
            // Elements are complete replacements, not patches. Validate their full shape on decode.
            baseline = JsonNode.Parse(patch.GetRawText());
        }
    }

    private static void MergeMiddlewareEntries(ref JsonNode? baseline, JsonElement patch,
        ConfigSchema schema, bool run, string path)
    {
        if (patch.ValueKind != JsonValueKind.Array || baseline is not JsonArray target)
            throw Error("HarnessConfigInvalidType", path, "Expected a middleware entry array.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var entry in patch.EnumerateArray())
        {
            var entryPath = $"{path}[{index++}]";
            if (entry.ValueKind != JsonValueKind.Object)
                throw Error("HarnessConfigInvalidType", entryPath, "Expected a middleware entry object.");
            string? name = null;
            JsonElement? config = null;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in entry.EnumerateObject())
            {
                if (!fields.Add(property.Name))
                    throw Error("HarnessConfigDuplicateProperty", entryPath + "." + property.Name, "Duplicate entry property.");
                switch (property.Name)
                {
                    case "name" when property.Value.ValueKind == JsonValueKind.String:
                        name = property.Value.GetString();
                        break;
                    case "config":
                        config = property.Value;
                        break;
                    case "name":
                        throw Error("HarnessConfigInvalidValue", entryPath + ".name", "Middleware identity must be a string.");
                    default:
                        throw Error("HarnessConfigUnknownProperty", entryPath + "." + property.Name, "Unknown middleware entry property.");
                }
            }
            if (string.IsNullOrWhiteSpace(name))
                throw Error("HarnessConfigInvalidValue", entryPath + ".name", "Middleware identity is required.");
            if (!seen.Add(name))
                throw Error("DuplicateMiddleware", entryPath + ".name", "Duplicate middleware identity.");
            if (schema.Properties is null || !schema.Properties.TryGetValue(name, out var settingsSchema))
                throw Error("MiddlewareNotDeclared", entryPath + ".name", "Middleware is not configurable for this harness.");
            var matching = target.OfType<JsonObject>().Where(candidate =>
                candidate["name"] is JsonValue value && value.TryGetValue<string>(out var candidateName) &&
                string.Equals(candidateName, name, StringComparison.Ordinal)).ToArray();
            if (matching.Length != 1)
                throw Error("HarnessConfigInvalidValue", entryPath + ".name", "Middleware defaults do not contain exactly one matching identity.");
            if (config is not { } settings) continue;
            var current = matching[0]["config"]?.DeepClone();
            MergeNode(ref current, settings, settingsSchema, run, entryPath + ".config");
            matching[0]["config"] = current;
        }
        baseline = target;
    }

    /// <summary>Applies one run override. A reset restores <paramref name="definition"/>: the value the agent config, the harness declaration or the middleware registration gives, which is the library default where the definition gives none.</summary>
    internal JsonElement ApplyRun(JsonElement baseline, JsonElement definition, RunOverride input, string path)
    {
        var patch = input.Config ?? JsonSerializer.SerializeToElement(new JsonObject(), HPDJsonContext.Default.JsonObject);
        if (patch.ValueKind != JsonValueKind.Object) throw Error("HarnessConfigInvalidType", path + ".config", "Expected an object.");
        var resets = input.Resets ?? [];
        var parsed = resets.Select(pointer => (Pointer: pointer, Parts: ParsePointer(pointer, path + ".resets"))).ToArray();
        var supplied = new List<string[]>();
        void Collect(JsonElement value, string[] prefix, ConfigSchema? schema)
        {
            if (schema?.Kind == ConfigKind.MiddlewareList && value.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in value.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("name", out var nameValue) ||
                        nameValue.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(nameValue.GetString()))
                    {
                        supplied.Add(prefix);
                        continue;
                    }
                    var name = nameValue.GetString()!;
                    // An empty configuration patch supplies nothing, so it cannot overlap a reset.
                    if (entry.TryGetProperty("config", out var config) &&
                        (config.ValueKind != JsonValueKind.Object || config.EnumerateObject().Any()))
                    {
                        ConfigSchema? child = null;
                        schema.Properties?.TryGetValue(name, out child);
                        Collect(config, [.. prefix, name], child);
                    }
                }
                return;
            }
            if (value.ValueKind != JsonValueKind.Object || !value.EnumerateObject().Any()) { supplied.Add(prefix); return; }
            foreach (var property in value.EnumerateObject())
            {
                ConfigSchema? child = null;
                schema?.Properties?.TryGetValue(property.Name, out child);
                Collect(property.Value, [.. prefix, property.Name], child);
            }
        }
        if (patch.EnumerateObject().Any()) Collect(patch, [], Schema);
        static bool Overlap(string[] first, string[] second) => first.Take(Math.Min(first.Length, second.Length))
            .SequenceEqual(second.Take(Math.Min(first.Length, second.Length)), StringComparer.Ordinal);
        for (var index = 0; index < parsed.Length; index++)
        {
            if (parsed.Take(index).Any(other => Overlap(other.Parts, parsed[index].Parts)) ||
                supplied.Any(other => Overlap(other, parsed[index].Parts)))
                throw Error("HarnessResetConflict", path + ".resets", "Reset and value targets must not overlap.");
        }
        JsonNode BuildReset(ConfigSchema schema, JsonElement defaults, string[] parts, int index)
        {
            if (schema.Kind == ConfigKind.MiddlewareList)
            {
                var name = parts[index];
                if (schema.Properties is null || !schema.Properties.TryGetValue(name, out var child) ||
                    defaults.ValueKind != JsonValueKind.Array)
                    throw Error("HarnessResetInvalid", path + ".resets", "Reset must target a declared middleware setting.");
                var matching = defaults.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("name", out var identity) && identity.ValueKind == JsonValueKind.String &&
                    string.Equals(identity.GetString(), name, StringComparison.Ordinal)).ToArray();
                if (matching.Length != 1 || !matching[0].TryGetProperty("config", out var settings))
                    throw Error("HarnessResetInvalid", path + ".resets", "Middleware library defaults are unavailable.");
                JsonNode? value;
                if (index == parts.Length - 1)
                {
                    if (!child.FullyOverridable) throw Error("HarnessRunOverrideNotSupported", path + ".resets", "Reset targets a construction-only setting.");
                    value = JsonNode.Parse(settings.GetRawText());
                }
                else value = BuildReset(child, settings, parts, index + 1);
                return new JsonArray(new JsonObject { ["name"] = name, ["config"] = value });
            }
            if (schema.Properties is null || !schema.Properties.TryGetValue(parts[index], out var property) ||
                defaults.ValueKind != JsonValueKind.Object || !defaults.TryGetProperty(parts[index], out var defaultValue))
                throw Error("HarnessResetInvalid", path + ".resets", "Reset must target a declared setting.");
            JsonNode? result;
            if (index == parts.Length - 1)
            {
                if (!property.FullyOverridable) throw Error("HarnessRunOverrideNotSupported", path + ".resets", "Reset targets a construction-only setting.");
                result = JsonNode.Parse(defaultValue.GetRawText());
            }
            else result = BuildReset(property, defaultValue, parts, index + 1);
            return new JsonObject { [parts[index]] = result };
        }
        foreach (var (_, parts) in parsed)
        {
            var resetPatch = BuildReset(Schema, definition, parts, 0);
            baseline = Merge(baseline, JsonSerializer.SerializeToElement(resetPatch, HPDJsonContext.Default.JsonNode), true, path + ".config");
        }
        return Merge(baseline, patch, true, path + ".config");
    }

    private static string[] ParsePointer(string pointer, string path)
    {
        if (string.IsNullOrEmpty(pointer) || pointer[0] != '/' || pointer.Split('/').Skip(1).Any(part =>
            System.Text.RegularExpressions.Regex.IsMatch(part, "~(?![01])")))
            throw Error("HarnessResetInvalid", path, "Expected a non-root RFC 6901 pointer.");
        return pointer[1..].Split('/').Select(part => part.Replace("~1", "/").Replace("~0", "~")).ToArray();
    }

    internal static AgentRunConfigurationException Error(string code, string path, string message)
        => new(code, path, message);
}

public sealed class ConfigContract<T>(Func<T> defaults, Func<JsonElement, T> read,
    Func<T, JsonElement> write, ConfigSchema schema, Action<T>? validate = null) : ConfigContract where T : class
{
    public override Type ConfigurationType => typeof(T);
    public override ConfigSchema Schema => schema;
    public override bool HasValidator => validate is not null;
    public override object CreateDefaults() => defaults();
    public override JsonElement Encode(object value)
    {
        if (value.GetType() != typeof(T)) throw Error("HarnessConfigTypeMismatch", "config", "Configuration must have its exact generated immutable type.");
        return write((T)value);
    }
    public override object Decode(JsonElement json) => read(json);
    public override void Validate(object value) => validate?.Invoke((T)value);
    public override object CreateHandle(object agentToken, string owner, object value)
        => new ConfigHandle<T>(agentToken, owner, (T)value);
    internal override object CreateMiddlewareHandle(object agentToken, string identity, object value)
        => new MiddlewareConfigHandle<T>(agentToken, identity, (T)value);
    internal override object CreateHarnessMiddlewareHandle(object agentToken, string harness, string identity, object value)
        => new HarnessMiddlewareConfigHandle<T>(agentToken, harness, identity, (T)value);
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

internal sealed record MiddlewareConfigurationEntry(ConfigDefinition Definition, object LibraryDefaults,
    object AgentDefaults, JsonElement AgentJson, object Handle);

internal sealed record HarnessConfigurationEntry(ToolHarnessFactory Factory, object LibraryDefaults,
    object AgentDefaults, JsonElement AgentJson, object Handle);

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
            var baseline = contract.CreateDefaults();
            contract.Validate(baseline);
            var libraryJson = contract.Encode(baseline);
            var agentJson = configured is not null ? contract.Encode(configured)
                : document is { } json ? contract.Merge(libraryJson, json, false, path + ".config") : libraryJson;
            var defaults = contract.Decode(agentJson);
            contract.Validate(defaults);
            var handle = contract.CreateMiddlewareHandle(token, definition.Identity, defaults);
            _middlewares.Add(definition.Identity, new(definition, baseline, defaults, agentJson, handle));
            return handle;
        }
        catch (AgentRunConfigurationException ex) { throw HarnessConfigurationDiagnostics.At(ex, path, null); }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {
            throw HarnessConfigurationDiagnostics.At(new AgentRunConfigurationException("HarnessConfigInvalidValue", "config",
                "Configuration does not match the generated contract.", innerException: ex), path, null);
        }
    }

    internal HarnessConfigurationEntry Bind(ToolHarnessFactory factory, JsonElement? document, object? configured, ToolHarnessReference? source = null)
    {
        var path = source?.SourcePath ?? "toolHarnesses[" + factory.Name + "]";
        try { return BindCore(factory, document, configured, path); }
        catch (AgentRunConfigurationException ex) { throw HarnessConfigurationDiagnostics.At(ex, source?.SourcePath ?? "toolHarnesses[" + factory.Name + "]", source?.SourceLocations); }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {
            throw HarnessConfigurationDiagnostics.At(new AgentRunConfigurationException(
                "HarnessConfigInvalidValue",
                "config",
                "Configuration does not match the generated immutable configuration contract.",
                innerException: ex), path, source?.SourceLocations);
        }
    }
    private HarnessConfigurationEntry BindCore(ToolHarnessFactory factory, JsonElement? document, object? configured, string path)
    {
        if (_entries.TryGetValue(factory.ActivationIdentity, out var existing)) return existing;
        var contract = factory.Configuration!;
        var baseline = contract.CreateDefaults();
        contract.Validate(baseline);
        var libraryJson = contract.Encode(baseline);
        var agentJson = configured is not null ? contract.Encode(configured)
            : document is { } json ? contract.Merge(libraryJson, json, false, path + ".config") : libraryJson;
        var defaults = contract.Decode(agentJson);
        contract.Validate(defaults);
        var entry = new HarnessConfigurationEntry(factory, baseline, defaults, agentJson,
            contract.CreateHandle(token, factory.ActivationIdentity, defaults));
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
                var json = contract.ApplyRun(entry.AgentJson, entry.AgentJson, input, path);
                object value;
                try { value = contract.Decode(json); }
                catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or
                    InvalidOperationException && ex is not AgentRunConfigurationException)
                {
                    throw ConfigContract.Error("HarnessConfigInvalidValue", path + ".config", "Value does not match the generated configuration contract.");
                }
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
        var effectiveJson = _entries.ToDictionary(
            static pair => pair.Key,
            static pair => pair.Value.AgentJson,
            StringComparer.Ordinal);
        var layers = inheritedLayers?
            .Select(static layer => layer.ToList())
            .ToList() ?? [];
        if (overrides.Count > 0)
            layers.Add(overrides);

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
                    var json = entry.Factory.Configuration!.ApplyRun(
                        effectiveJson[owner], entry.AgentJson, input, path);
                    object value;
                    try
                    {
                        value = entry.Factory.Configuration.Decode(json);
                    }
                    catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or
                        InvalidOperationException && ex is not AgentRunConfigurationException)
                    {
                        throw ConfigContract.Error(
                            "HarnessConfigInvalidValue",
                            path + ".config",
                            "Value does not match the generated configuration contract.");
                    }
                    entry.Factory.Configuration.Validate(value);
                    effectiveJson[owner] = json;
                    values[owner] = value;
                }
                catch (AgentRunConfigurationException ex)
                {
                    throw HarnessConfigurationDiagnostics.At(ex, path, input.SourceLocations);
                }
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
