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
    /// <param name="functionName">The function name, or a qualified <c>HarnessName.FunctionName</c> reference to the same harness.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>The same definition.</returns>
    /// <exception cref="ArgumentException">The function name is empty or the qualified harness name does not match <typeparamref name="T"/>.</exception>
    /// <exception cref="InvalidOperationException">The harness or generated function is not found.</exception>
    public static AgentConfig WithTool<T>(this AgentConfig config, string functionName, IToolMetadata? context = null) where T : class
        => AddTool(config, typeof(T), functionName, context, typeof(T).Name);

    /// <summary>Adds one generated function of the harness type <paramref name="toolharnessType"/>.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="toolharnessType">The harness type.</param>
    /// <param name="functionName">The function name, or a qualified <c>HarnessName.FunctionName</c> reference to the same harness.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>The same definition.</returns>
    /// <exception cref="ArgumentException">The function name is empty or the qualified harness name does not match <paramref name="toolharnessType"/>.</exception>
    /// <exception cref="InvalidOperationException">The harness or generated function is not found.</exception>
    public static AgentConfig WithTool(this AgentConfig config, Type toolharnessType, string functionName, IToolMetadata? context = null)
    {
        ArgumentNullException.ThrowIfNull(toolharnessType);
        return AddTool(config, toolharnessType, functionName, context, null);
    }

    /// <summary>Adds one generated function using a qualified <c>HarnessName.FunctionName</c> reference.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="toolReference">The qualified function reference.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>The same definition.</returns>
    /// <exception cref="ArgumentException">The reference is not in <c>HarnessName.FunctionName</c> format.</exception>
    /// <exception cref="InvalidOperationException">The harness or generated function is not found.</exception>
    public static AgentConfig WithTool(this AgentConfig config, string toolReference, IToolMetadata? context = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var (toolharnessName, toolName) = ParseQualifiedToolReference(toolReference);
        AddGeneratedTool(config, GeneratedAgentCatalog.GetHarness(toolharnessName), toolName, context);
        return config;
    }

    /// <summary>Adds the harness <typeparamref name="T"/>, activated through its generated registration.</summary>
    /// <typeparam name="T">The harness type.</typeparam>
    /// <param name="config">The definition.</param>
    /// <param name="context">Optional harness metadata. Metadata with a generated JSON contract is written as data; other metadata is process-local.</param>
    /// <returns>The same definition.</returns>
    /// <exception cref="InvalidOperationException">The harness has no generated registration.</exception>
    public static AgentConfig WithToolHarness<T>(this AgentConfig config, IToolMetadata? context = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(config);
        AddReference(config, GeneratedAgentCatalog.GetHarness(typeof(T)), context);
        return config;
    }

    /// <summary>
    /// Adds the harness <typeparamref name="T"/> with per-harness options: its settings, the settings of its
    /// configurable middleware, supplied dependencies, middleware activation overrides, and skill sources.
    /// </summary>
    /// <typeparam name="T">The harness type.</typeparam>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Sets the harness options.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>The same definition.</returns>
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
        var reference = AddReference(config, factory, context);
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
                reference.Config = merged.Clone();
            }
            else
            {
                var captured = contract.Decode(contract.Encode(options.Configuration));
                contract.Validate(captured);
                reference.Config = contract.Encode(captured).Clone();
            }
        }

        if (options.MiddlewareConfigs.Count > 0)
            ApplyMiddlewareConfigs(reference, factory, options.MiddlewareConfigs);

        if (options.Dependencies.Count > 0)
        {
            if (reference.Dependencies is { Count: > 0 })
                throw new InvalidOperationException(
                    $"Harness '{factory.ActivationIdentity}' already has supplied dependencies.");
            reference.Dependencies = new Dictionary<Type, object>(options.Dependencies);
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
            reference.MiddlewareOverrides = registeredOverrides;
        }

        if (options.SkillSources.Count > 0)
            reference.SkillSources = [.. reference.SkillSources ?? [], .. options.SkillSources];

        if (options.StoredSkillSources.Count > 0)
        {
            // A selector against the runtime's store is definition data; an explicit store is process-local.
            var runtimeStore = options.StoredSkillSources.Where(static source => source.Store is null).ToArray();
            var explicitStores = options.StoredSkillSources.Where(static source => source.Store is not null).ToArray();
            if (runtimeStore.Length > 0)
                reference.StoredSkills = [.. reference.StoredSkills ?? [], .. runtimeStore.Select(static source => source.Query)];
            if (explicitStores.Length > 0)
                reference.SkillStores = [.. reference.SkillStores ?? [],
                    .. explicitStores.Select(static source => new ToolHarnessSkillStoreSource(source.Store!, source.Query))];
        }

        return config;
    }

    /// <summary>Adds the harness <typeparamref name="T"/> with a supplied instance, used instead of generated activation.</summary>
    /// <typeparam name="T">The harness type.</typeparam>
    /// <param name="config">The definition.</param>
    /// <param name="instance">The harness instance. It is a process-local part of the reference.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>The same definition.</returns>
    /// <exception cref="InvalidOperationException">The harness has no generated registration, or already has a supplied instance.</exception>
    public static AgentConfig WithToolHarness<T>(this AgentConfig config, T instance, IToolMetadata? context = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(instance);
        var factory = GeneratedAgentCatalog.GetHarness(typeof(T));

        if (config.ToolHarnesses.Any(reference =>
                reference.Instance is not null &&
                (string.Equals(reference.Name, factory.ActivationIdentity, StringComparison.Ordinal) ||
                 string.Equals(reference.Name, factory.Name, StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidOperationException(
                $"Harness '{factory.ActivationIdentity}' is already registered by instance.");
        }

        // The instance is a process-local part of the harness reference; its functions are created through
        // the generated ToolHarnessFactory delegate.
        AddReference(config, factory, context).Instance = instance;
        return config;
    }

    /// <summary>Adds the harness type <paramref name="toolharnessType"/>, activated through its generated registration.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="toolharnessType">The harness type.</param>
    /// <param name="context">Optional harness metadata.</param>
    /// <returns>The same definition.</returns>
    /// <exception cref="InvalidOperationException">The harness has no generated registration.</exception>
    public static AgentConfig WithToolHarness(this AgentConfig config, Type toolharnessType, IToolMetadata? context = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(toolharnessType);
        AddReference(config, GeneratedAgentCatalog.GetHarness(toolharnessType), context);
        return config;
    }

    private static AgentConfig AddTool(AgentConfig config, Type toolharnessType, string functionName,
        IToolMetadata? context, string? genericName)
    {
        ArgumentNullException.ThrowIfNull(config);
        var toolharnessName = toolharnessType.Name;
        var (qualifiedToolHarnessName, toolName) = ParseToolReference(functionName, toolharnessName);

        if (!string.Equals(qualifiedToolHarnessName, toolharnessName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(genericName is null
                    ? $"Tool reference '{functionName}' targets toolharness '{qualifiedToolHarnessName}', but the toolharness type is '{toolharnessName}'."
                    : $"Tool reference '{functionName}' targets toolharness '{qualifiedToolHarnessName}', but the generic type is '{toolharnessName}'.",
                nameof(functionName));
        }

        AddGeneratedTool(config, GeneratedAgentCatalog.GetHarness(toolharnessType), toolName, context);
        return config;
    }

    private static void AddGeneratedTool(AgentConfig config, ToolHarnessFactory factory, string functionName, IToolMetadata? context)
    {
        var availableFunctions = factory.FunctionNames ?? Array.Empty<string>();
        if (!availableFunctions.Contains(functionName, StringComparer.Ordinal))
        {
            var availableList = availableFunctions.Length == 0
                ? "(none)"
                : string.Join(", ", availableFunctions);

            throw new InvalidOperationException(
                $"Function '{functionName}' was not found on toolharness '{factory.Name}'. " +
                $"Available generated functions: {availableList}.");
        }

        var reference = AddReference(config, factory, context);
        reference.Functions = reference.Functions is { } existing
            ? existing.Append(functionName).Distinct(StringComparer.Ordinal).ToList()
            : [functionName];
    }

    /// <summary>Merges middleware configuration into the harness's composed configuration.</summary>
    private static void ApplyMiddlewareConfigs(ToolHarnessReference reference, ToolHarnessFactory factory,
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
        reference.Config = merged.Clone();
    }

    /// <summary>Finds or adds the reference to <paramref name="factory"/>'s harness and records its metadata.</summary>
    private static ToolHarnessReference AddReference(AgentConfig config, ToolHarnessFactory factory, IToolMetadata? context)
    {
        var reference = config.ToolHarnesses.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, factory.Name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate.Name, factory.ActivationIdentity, StringComparison.Ordinal));
        if (reference is null)
        {
            reference = new ToolHarnessReference { Name = factory.ActivationIdentity };
            config.ToolHarnesses.Add(reference);
        }

        if (context is not null)
        {
            // Metadata with a JSON contract is definition data; metadata without one stays a
            // process-local part of the reference.
            reference.Context = context;
            if (factory.SerializeMetadata is null)
                return reference;
            try
            {
                reference.Metadata = factory.SerializeMetadata(context).Clone();
                reference.Context = null;
            }
            catch (NotSupportedException)
            {
            }
            catch (Exception exception) when (exception is JsonException or InvalidCastException)
            {
                throw new AgentRunConfigurationException(
                    "HarnessMetadataSerializationFailed",
                    $"toolHarnesses[{reference.Name}].metadata",
                    $"Metadata for harness '{factory.Name}' does not match its generated metadata contract.",
                    innerException: exception);
            }
        }

        return reference;
    }

    private static (string ToolHarnessName, string FunctionName) ParseToolReference(string functionName, string defaultToolHarnessName)
    {
        if (string.IsNullOrWhiteSpace(functionName))
            throw new ArgumentException("Function name cannot be empty.", nameof(functionName));

        return functionName.Contains('.')
            ? ParseQualifiedToolReference(functionName)
            : (defaultToolHarnessName, functionName);
    }

    private static (string ToolHarnessName, string FunctionName) ParseQualifiedToolReference(string toolReference)
    {
        if (string.IsNullOrWhiteSpace(toolReference))
            throw new ArgumentException("Tool reference cannot be empty.", nameof(toolReference));

        var parts = toolReference.Split('.');
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
        {
            throw new ArgumentException(
                $"Tool reference '{toolReference}' must use 'ToolHarnessName.FunctionName' format.",
                nameof(toolReference));
        }

        return (parts[0], parts[1]);
    }
}
