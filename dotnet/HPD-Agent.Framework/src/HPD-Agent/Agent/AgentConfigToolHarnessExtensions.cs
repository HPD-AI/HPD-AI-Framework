using System.Text.Json;

namespace HPD.Agent;

/// <summary>Methods that add harness references, and single generated functions, to an agent definition.</summary>
/// <remarks>
/// Each method writes a <see cref="ToolHarnessReference"/> named by the harness's exact generated activation identity.
/// Harnesses that a selected harness's skills reference are selected when the agent is built, from the definition.
/// </remarks>
public static class AgentConfigToolHarnessExtensions
{
    /// <summary>Adds one generated function of <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The harness type.</typeparam>
    /// <param name="config">The definition.</param>
    /// <param name="functionName">The function name, exactly as the harness declares it.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="ArgumentException">The function name is empty.</exception>
    /// <exception cref="InvalidOperationException">The harness or generated function is not found.</exception>
    public static AgentConfig WithTool<T>(this AgentConfig config, string functionName, IToolMetadata? context = null) where T : class
        => AddTool(config, typeof(T), functionName, context);

    /// <summary>Adds one generated function of the harness type <paramref name="toolharnessType"/>.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="toolharnessType">The harness type.</param>
    /// <param name="functionName">The function name, exactly as the harness declares it.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="ArgumentException">The function name is empty.</exception>
    /// <exception cref="InvalidOperationException">The harness or generated function is not found.</exception>
    public static AgentConfig WithTool(this AgentConfig config, Type toolharnessType, string functionName, IToolMetadata? context = null)
    {
        ArgumentNullException.ThrowIfNull(toolharnessType);
        return AddTool(config, toolharnessType, functionName, context);
    }

    /// <summary>Adds the harness <typeparamref name="T"/>, activated through its generated registration.</summary>
    /// <typeparam name="T">The harness type.</typeparam>
    /// <param name="config">The definition.</param>
    /// <param name="context">Optional harness metadata. Metadata with a generated JSON contract is written as data; other metadata is process-local.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="InvalidOperationException">The harness has no generated registration.</exception>
    public static AgentConfig WithToolHarness<T>(this AgentConfig config, IToolMetadata? context = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(config);
        var (updated, reference) = AddReference(config, GeneratedAgentCatalog.GetHarness(typeof(T)), context);
        return Store(updated, reference);
    }

    /// <summary>
    /// Adds the harness <typeparamref name="T"/> with per-harness options: its settings, the settings of its
    /// configurable middleware, supplied dependencies, middleware activation overrides, and skill sources.
    /// </summary>
    /// <typeparam name="T">The harness type.</typeparam>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Sets the harness options.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// Settings are written as JSON through the harness's generated contracts. Dependencies, middleware overrides,
    /// code skill sources, and explicit skill stores are process-local parts of the reference; a stored-skill
    /// selector against the runtime's skill store is data.
    /// </remarks>
    /// <example>
    /// <code>
    /// config.WithToolHarness&lt;DatabaseToolHarness&gt;(opts =>
    ///     opts.OverrideMiddleware&lt;DbAuditMiddleware&gt;(context =&gt;
    ///         ToolHarnessMiddlewareActivation.ExecutionOwned(new DbAuditMiddleware(context.GetRequiredService&lt;IAuditLog&gt;()))));
    /// </code>
    /// </example>
    public static AgentConfig WithToolHarness<T>(this AgentConfig config, Action<ToolHarnessOptions> configure, IToolMetadata? context = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        var factory = GeneratedAgentCatalog.GetHarness(typeof(T));
        var (updated, reference) = AddReference(config, factory, context);
        var options = new ToolHarnessOptions();
        configure(options);

        if (options.Configuration is not null)
        {
            var contract = factory.Configuration ?? throw new InvalidOperationException(
                $"Harness '{factory.ActivationIdentity}' has no generated settings contract.");
            if (contract is ComposedHarnessConfigurationContract composed)
            {
                var baseline = composed.Encode(composed.CreateDefaults());
                if (reference.Config is { } existing)
                    baseline = composed.Merge(baseline, existing, false, "config");
                var merged = composed.Merge(baseline, composed.EncodeOwnerConfig(options.Configuration), false, "config");
                composed.Validate(composed.Decode(merged));
                reference = reference with { Config = merged.Clone() };
            }
            else
            {
                var captured = contract.Decode(contract.Encode(options.Configuration));
                contract.Validate(captured);
                reference = reference with { Config = contract.Encode(captured).Clone() };
            }
        }

        if (options.MiddlewareConfigs.Count > 0)
            reference = ApplyMiddlewareConfigs(reference, factory, options.MiddlewareConfigs);

        if (options.Dependencies.Count > 0)
        {
            if (reference.Dependencies is { Count: > 0 })
                throw new InvalidOperationException(
                    $"Harness '{factory.ActivationIdentity}' already has supplied dependencies.");
            reference = reference with { Dependencies = new Dictionary<Type, object>(options.Dependencies) };
        }

        if (options.MiddlewareOverrides.Count > 0)
        {
            var toolharnessName = factory.ActivationIdentity;
            var declared = (factory.Middleware ?? [])
                .Concat(factory.EagerMiddleware ?? [])
                .Select(static descriptor => descriptor.MiddlewareType)
                .ToHashSet();
            foreach (var middlewareType in options.MiddlewareOverrides.Keys)
            {
                if (!declared.Contains(middlewareType))
                    throw new InvalidOperationException($"ToolHarness '{toolharnessName}' cannot override undeclared middleware '{middlewareType}'.");
            }
            var registeredOverrides = reference.MiddlewareOverrides is null
                ? new Dictionary<Type, ToolHarnessMiddlewareFactory>()
                : new Dictionary<Type, ToolHarnessMiddlewareFactory>(reference.MiddlewareOverrides);
            foreach (var pair in options.MiddlewareOverrides)
            {
                if (!registeredOverrides.TryAdd(pair.Key, pair.Value))
                    throw new InvalidOperationException(
                        $"Duplicate ToolHarness middleware overrides were registered: {toolharnessName}:{pair.Key.FullName}");
            }
            reference = reference with { MiddlewareOverrides = registeredOverrides };
        }

        if (options.SkillSources.Count > 0)
            reference = reference with { SkillSources = [.. reference.SkillSources ?? [], .. options.SkillSources] };

        if (options.StoredSkillSources.Count > 0)
        {
            // A selector against the runtime's store is definition data; an explicit store is process-local.
            var runtimeStore = options.StoredSkillSources.Where(static source => source.Store is null).ToArray();
            var explicitStores = options.StoredSkillSources.Where(static source => source.Store is not null).ToArray();
            if (runtimeStore.Length > 0)
                reference = reference with { StoredSkills = [.. reference.StoredSkills ?? [], .. runtimeStore.Select(static source => source.Query)] };
            if (explicitStores.Length > 0)
                reference = reference with { SkillStores = [.. reference.SkillStores ?? [],
                    .. explicitStores.Select(static source => new ToolHarnessSkillStoreSource(source.Store!, source.Query))] };
        }

        return Store(updated, reference);
    }

    /// <summary>Adds the harness <typeparamref name="T"/> with a supplied instance, used instead of generated activation.</summary>
    /// <typeparam name="T">The harness type.</typeparam>
    /// <param name="config">The definition.</param>
    /// <param name="instance">The harness instance. It is a process-local part of the reference.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="InvalidOperationException">The harness has no generated registration, or already has a supplied instance.</exception>
    public static AgentConfig WithToolHarness<T>(this AgentConfig config, T instance, IToolMetadata? context = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(instance);
        var factory = GeneratedAgentCatalog.GetHarness(typeof(T));

        if (config.ToolHarnesses.Any(reference =>
                reference.Instance is not null &&
                string.Equals(reference.Name, factory.ActivationIdentity, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"Harness '{factory.ActivationIdentity}' is already registered by instance.");
        }

        // The instance is a process-local part of the harness reference; its functions are created through
        // the generated ToolHarnessFactory delegate.
        var (updated, reference) = AddReference(config, factory, context);
        return Store(updated, reference with { Instance = instance });
    }

    /// <summary>Adds the harness type <paramref name="toolharnessType"/>, activated through its generated registration.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="toolharnessType">The harness type.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="InvalidOperationException">The harness has no generated registration.</exception>
    public static AgentConfig WithToolHarness(this AgentConfig config, Type toolharnessType, IToolMetadata? context = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(toolharnessType);
        var (updated, reference) = AddReference(config, GeneratedAgentCatalog.GetHarness(toolharnessType), context);
        return Store(updated, reference);
    }

    private static AgentConfig AddTool(AgentConfig config, Type toolharnessType, string functionName, IToolMetadata? context)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(functionName);
        return AddGeneratedTool(config, GeneratedAgentCatalog.GetHarness(toolharnessType), functionName, context);
    }

    private static AgentConfig AddGeneratedTool(AgentConfig config, ToolHarnessFactory factory, string functionName, IToolMetadata? context)
    {
        var availableFunctions = factory.FunctionNames ?? Array.Empty<string>();
        if (!availableFunctions.Contains(functionName, StringComparer.Ordinal))
        {
            var availableList = availableFunctions.Length == 0
                ? "(none)"
                : string.Join(", ", availableFunctions);

            throw new InvalidOperationException(
                $"Function '{functionName}' was not found on toolharness '{factory.ActivationIdentity}'. " +
                $"Available generated functions: {availableList}.");
        }

        var (updated, reference) = AddReference(config, factory, context);
        return Store(updated, reference with
        {
            Functions = reference.Functions is { } existing
                ? [.. existing.Append(functionName).Distinct(StringComparer.Ordinal)]
                : [functionName]
        });
    }

    /// <summary>Merges middleware configuration into the harness's composed configuration.</summary>
    private static ToolHarnessReference ApplyMiddlewareConfigs(ToolHarnessReference reference, ToolHarnessFactory factory,
        IReadOnlyDictionary<Type, object> configs)
    {
        if (factory.Configuration is not ComposedHarnessConfigurationContract composed)
            throw new InvalidOperationException($"Harness '{factory.ActivationIdentity}' declares no configurable middleware.");
        var entries = new System.Text.Json.Nodes.JsonArray();
        foreach (var (middlewareType, middlewareConfig) in configs)
        {
            var definitions = (factory.Middleware ?? []).Concat(factory.EagerMiddleware ?? [])
                .Where(descriptor => descriptor.MiddlewareType == middlewareType && descriptor.Config is not null)
                .Select(descriptor => descriptor.Config!).ToArray();
            if (definitions.Length != 1)
                throw new InvalidOperationException(
                    $"Harness '{factory.ActivationIdentity}' does not declare configurable middleware '{middlewareType}'.");
            var definition = definitions[0];
            definition.Contract.Validate(middlewareConfig);
            entries.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = definition.Identity,
                ["config"] = System.Text.Json.Nodes.JsonNode.Parse(definition.Contract.Encode(middlewareConfig).GetRawText())
            });
        }
        var baseline = composed.Encode(composed.CreateDefaults());
        if (reference.Config is { } existing)
            baseline = composed.Merge(baseline, existing, false, "config");
        var patch = JsonSerializer.SerializeToElement(
            new System.Text.Json.Nodes.JsonObject { ["middlewares"] = entries }, HPDJsonContext.Default.JsonObject);
        var merged = composed.Merge(baseline, patch, false, "config");
        composed.Validate(composed.Decode(merged));
        return reference with { Config = merged.Clone() };
    }

    /// <summary>Finds or adds the reference to <paramref name="factory"/>'s harness and records its metadata.</summary>
    private static (AgentConfig Config, ToolHarnessReference Reference) AddReference(
        AgentConfig config, ToolHarnessFactory factory, IToolMetadata? context)
    {
        var reference = config.ToolHarnesses.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, factory.ActivationIdentity, StringComparison.Ordinal));
        if (reference is null)
        {
            reference = new ToolHarnessReference { Name = factory.ActivationIdentity };
            config = config with { ToolHarnesses = config.ToolHarnesses.Add(reference) };
        }

        if (context is not null)
        {
            // Metadata with a JSON contract is definition data; metadata without one stays a
            // process-local part of the reference.
            reference = reference with { Context = context };
            if (factory.SerializeMetadata is null)
                return (config, reference);
            try
            {
                reference = reference with { Metadata = factory.SerializeMetadata(context).Clone(), Context = null };
            }
            catch (NotSupportedException)
            {
            }
            catch (Exception exception) when (exception is JsonException or InvalidCastException)
            {
                throw new AgentRunConfigurationException(
                    "HarnessMetadataSerializationFailed",
                    $"toolHarnesses[{reference.Name}].metadata",
                    $"Metadata for harness '{factory.ActivationIdentity}' does not match its generated metadata contract.",
                    innerException: exception);
            }
        }

        return (config, reference);
    }

    /// <summary>Replaces the reference with the same name in the definition's harness list.</summary>
    private static AgentConfig Store(AgentConfig config, ToolHarnessReference reference)
    {
        var index = config.ToolHarnesses.FindIndex(candidate =>
            string.Equals(candidate.Name, reference.Name, StringComparison.Ordinal));
        return config with
        {
            ToolHarnesses = index >= 0 ? config.ToolHarnesses.SetItem(index, reference) : config.ToolHarnesses.Add(reference)
        };
    }
}
