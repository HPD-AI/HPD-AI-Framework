using HPD.Serialization;
using HPD.Agent.Providers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent.Serialization;

/// <summary>AOT-safe JSON/YAML serialization helpers for HPD agent configuration documents.</summary>
public static class HpdAgentConfigSerializer
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonObject, SourceMap> Sources = new();
    private sealed record SourceMap(IReadOnlyDictionary<string, HpdConfigSourceLocation> Locations);
    private static AgentRunConfig? Attach(AgentRunConfig? config, JsonObject root)
    {
        if (config is not null && Sources.TryGetValue(root, out var source))
        {
            foreach (var entry in config.Harnesses) entry.SourceLocations = source.Locations;
            foreach (var entry in config.Middlewares) entry.SourceLocations = source.Locations;
        }
        return config;
    }
    private static AgentConfig? Attach(AgentConfig? config, JsonObject root)
    {
        if (config is null || !Sources.TryGetValue(root, out var source))
            return config;

        config = config with
        {
            ToolHarnesses =
            [
                .. config.ToolHarnesses.Select((reference, index) => reference with
                {
                    SourcePath = $"toolHarnesses[{index}]",
                    SourceLocations = source.Locations
                })
            ]
        };
        if (config.Mcp is { } mcp)
        {
            config = config with
            {
                Mcp = mcp with
                {
                    Servers =
                    [
                        .. mcp.Servers.Select((server, index) => server with
                        {
                            SourcePath = $"mcp.servers[{index}]",
                            SourceLocations = source.Locations
                        })
                    ],
                    Manifests =
                    [
                        .. mcp.Manifests.Select((manifest, index) => manifest with
                        {
                            SourcePath = $"mcp.manifests[{index}]",
                            SourceLocations = source.Locations
                        })
                    ]
                }
            };
        }
        return config;
    }

    public static AgentRunConfig? DeserializeRunConfig(string text, HpdConfigFormat format = HpdConfigFormat.Json)
    {
        var root = ParseObject(text, format);
        if (root is null) return null;
        if (ExtractPayloads(root).FirstOrDefault() is { } payload)
            ThrowProviderCompositionNotInstalled(payload.Path);
        var decoded = JsonSerializer.Deserialize(root.ToJsonString(), HPDJsonContext.Default.AgentRunConfig);
        decoded?.ValidateResets();
        return Attach(decoded, root);
    }

    public static string Serialize(AgentRunConfig config, HpdConfigFormat format = HpdConfigFormat.Json)
    {
        ValidatePortableClients("clients", config.Clients);
        EnsureProviderCompositionNotRequired("clients", config.Clients);
        return HpdConfigSerializer.Serialize(config, HPDJsonContext.Default.AgentRunConfig, format);
    }

    /// <summary>Deserializes a portable subagent run configuration from JSON or YAML.</summary>
    public static SubAgentRunConfig? DeserializeSubAgentRunConfig(
        string text,
        HpdConfigFormat format = HpdConfigFormat.Json)
    {
        var root = ParseObject(text, format);
        if (root is null) return null;
        if (ExtractPayloads(root).FirstOrDefault() is { } payload)
            ThrowProviderCompositionNotInstalled(payload.Path);
        var decoded = JsonSerializer.Deserialize(root.ToJsonString(), HPDJsonContext.Default.SubAgentRunConfig);
        decoded?.ValidateResets();
        return AttachSubAgent(decoded, root);
    }

    /// <summary>Serializes a portable subagent run configuration to JSON or YAML.</summary>
    public static string Serialize(
        SubAgentRunConfig config,
        HpdConfigFormat format = HpdConfigFormat.Json)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidatePortableClients("clients", config.Clients);
        EnsureProviderCompositionNotRequired("clients", config.Clients);
        return HpdConfigSerializer.Serialize(config, HPDJsonContext.Default.SubAgentRunConfig, format);
    }
    public static AgentConfig? ReadFile(string path)
        => ReadFileWithSource(path)?.Config;

    /// <summary>Reads a configuration file and preserves its host loading context.</summary>
    public static LoadedAgentConfig? ReadFileWithSource(string path)
    {
        var config = Deserialize(File.ReadAllText(path), GetFileFormat(path));
        return Loaded(config, path);
    }

    public static ValueTask<AgentConfig?> ReadFileAsync(
        string path,
        CancellationToken cancellationToken = default)
        => ReadPortableFileAsync(path, cancellationToken);

    /// <summary>Reads a configuration file asynchronously and preserves its host loading context.</summary>
    public static async ValueTask<LoadedAgentConfig?> ReadFileWithSourceAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var config = Deserialize(
            await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false),
            GetFileFormat(path));
        return Loaded(config, path);
    }

    /// <summary>Reads JSON or YAML and binds its provider-specific payloads through a generated composition.</summary>
    /// <param name="path">The configuration file path. The <c>.yaml</c> and <c>.yml</c> extensions select YAML; all others select JSON.</param>
    /// <param name="providerComposition">The consuming host's generated provider composition.</param>
    /// <returns>The deserialized configuration, or <see langword="null"/> when the document is null.</returns>
    public static AgentConfig? ReadFile(string path, ProviderComposition providerComposition)
        => ReadFileWithSource(path, providerComposition)?.Config;

    /// <summary>Reads a composed configuration file and preserves its host loading context.</summary>
    public static LoadedAgentConfig? ReadFileWithSource(
        string path,
        ProviderComposition providerComposition)
    {
        var config = Deserialize(
            File.ReadAllText(path),
            providerComposition,
            GetFileFormat(path));
        return Loaded(config, path);
    }

    /// <summary>Reads JSON or YAML asynchronously and binds its provider-specific payloads through a generated composition.</summary>
    /// <param name="path">The configuration file path. The <c>.yaml</c> and <c>.yml</c> extensions select YAML; all others select JSON.</param>
    /// <param name="providerComposition">The consuming host's generated provider composition.</param>
    /// <param name="cancellationToken">A token that cancels file reading.</param>
    /// <returns>The deserialized configuration, or <see langword="null"/> when the document is null.</returns>
    public static async ValueTask<AgentConfig?> ReadFileAsync(
        string path,
        ProviderComposition providerComposition,
        CancellationToken cancellationToken = default)
        => (await ReadFileWithSourceAsync(path, providerComposition, cancellationToken)
            .ConfigureAwait(false))?.Config;

    /// <summary>Reads a composed configuration file and preserves its host loading context.</summary>
    public static async ValueTask<LoadedAgentConfig?> ReadFileWithSourceAsync(
        string path,
        ProviderComposition providerComposition,
        CancellationToken cancellationToken = default)
    {
        var config = Deserialize(
            await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false),
            providerComposition,
            GetFileFormat(path));
        return Loaded(config, path);
    }

    public static void WriteFile(string path, AgentConfig config)
    {
        EnsureProviderCompositionNotRequired(config);
        HpdConfigSerializer.WriteFile(path, config, HPDJsonContext.Default.AgentConfig);
    }

    public static ValueTask WriteFileAsync(
        string path,
        AgentConfig config,
        CancellationToken cancellationToken = default)
    {
        EnsureProviderCompositionNotRequired(config);
        return HpdConfigSerializer.WriteFileAsync(
            path,
            config,
            HPDJsonContext.Default.AgentConfig,
            cancellationToken);
    }

    public static string Serialize(AgentConfig config, HpdConfigFormat format = HpdConfigFormat.Json)
    {
        EnsureProviderCompositionNotRequired(config);
        return HpdConfigSerializer.Serialize(config, HPDJsonContext.Default.AgentConfig, format);
    }

    public static AgentConfig? Deserialize(string text, HpdConfigFormat format = HpdConfigFormat.Json)
    {
        var root = ParseObject(text, format);
        var payload = root is null ? null : ExtractPayloads(root).FirstOrDefault();
        if (payload is not null)
            ThrowProviderCompositionNotInstalled(payload.Path);
        return root is null
            ? null
            : Attach(JsonSerializer.Deserialize(root.ToJsonString(), HPDJsonContext.Default.AgentConfig), root);
    }

    private static async ValueTask<AgentConfig?> ReadPortableFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        return (await ReadFileWithSourceAsync(path, cancellationToken).ConfigureAwait(false))?.Config;
    }

    private static LoadedAgentConfig? Loaded(AgentConfig? config, string path)
    {
        if (config is null)
            return null;

        var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new InvalidOperationException("The configuration file has no parent directory.");
        return new LoadedAgentConfig(NormalizeRelativeReferences(config, sourceDirectory), sourceDirectory);
    }

    private static AgentConfig NormalizeRelativeReferences(AgentConfig config, string sourceDirectory)
    {
        if (config.Mcp is not { } mcp)
            return config;

        return config with
        {
            Mcp = mcp with
            {
                Manifests =
                [
                    .. mcp.Manifests.Select(manifest =>
                        string.IsNullOrWhiteSpace(manifest.Path) || Path.IsPathRooted(manifest.Path)
                            ? manifest
                            : manifest with { Path = Path.GetFullPath(manifest.Path, sourceDirectory) })
                ]
            }
        };
    }

    private static HpdConfigFormat GetFileFormat(string path)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".yaml" or ".yml" => HpdConfigFormat.Yaml,
            _ => HpdConfigFormat.Json
        };

    private static void EnsureProviderCompositionNotRequired(AgentConfig config)
    {
        ValidatePortableDefinition(config);
        EnsureProviderCompositionNotRequired("clients", config.Clients);
        for (var index = 0; index < config.ProviderProfiles.Length; index++)
        {
            EnsureProviderCompositionNotRequired(
                $"providerProfiles[{index}].clients",
                config.ProviderProfiles[index].Clients);
        }
    }

    private static void EnsureProviderCompositionNotRequired(string path, AgentClientsConfig clients)
        => EnsureProviderCompositionNotRequired(
            path,
            family => clients.GetFamilyConfig(family) is { } client
                ? (client.ProviderConfig is not null || GetOperationOptions(client) is not null)
                : false);

    private static void EnsureProviderCompositionNotRequired(string path, AgentClientsConfigOverrides clients)
        => EnsureProviderCompositionNotRequired(
            path,
            family => clients.GetFamilyConfig(family) is { } layer && ProviderClientConfigs.HasProviderPayload(layer));

    private static void EnsureProviderCompositionNotRequired(
        string path,
        Func<ProviderClientFamily, bool> carriesPayload)
    {
        foreach (var (_, family) in FamilyNames)
            if (carriesPayload(family))
                ThrowProviderCompositionNotInstalled($"{path}.{family}");
    }

    private static void ThrowProviderCompositionNotInstalled(string path)
        => throw new AgentRunConfigurationException(
            "ProviderCompositionNotInstalled",
            path,
            $"Provider-specific configuration at '{path}' requires the consuming host's generated provider composition.");

    /// <summary>
    /// Deserializes an agent configuration and binds provider-specific family payloads through
    /// the immutable generated provider composition.
    /// </summary>
    public static AgentConfig? Deserialize(
        string text,
        ProviderComposition providerComposition,
        HpdConfigFormat format = HpdConfigFormat.Json)
    {
        ArgumentNullException.ThrowIfNull(providerComposition);
        var root = ParseObject(text, format);
        if (root is null)
            return null;

        NormalizeProviderProfiles(root, providerComposition);
        var payloads = ExtractPayloads(root);
        var config = JsonSerializer.Deserialize(root.ToJsonString(), HPDJsonContext.Default.AgentConfig);
        if (config is null)
            return null;

        foreach (var payload in payloads)
        {
            var target = payload.ProfileIndex is null
                ? config.Clients.GetFamilyConfig(payload.Family)
                : payload.ProfileIndex.Value >= 0 && payload.ProfileIndex.Value < config.ProviderProfiles.Length
                    ? config.ProviderProfiles[payload.ProfileIndex.Value].Clients.GetFamilyConfig(payload.Family)
                    : null;
            if (target is null)
                continue;

            var providerKey = ResolvePayloadProviderKey(
                providerComposition, payload, target.Provider?.Key);
            var (providerConfig, options) = BindPayloads(providerComposition, providerKey, payload);
            var bound = ProviderClientConfigs.WithBoundPayloads(target, providerConfig, options);
            if (payload.ProfileIndex is null)
                config = config with { Clients = config.Clients.WithFamilyConfig(payload.Family, bound) };
            else
            {
                var profile = config.ProviderProfiles[payload.ProfileIndex.Value];
                config = config with
                {
                    ProviderProfiles = config.ProviderProfiles.SetItem(payload.ProfileIndex.Value, profile with
                    {
                        Clients = profile.Clients.WithFamilyConfig(payload.Family, bound)
                    })
                };
            }
        }

        return Attach(config, root);
    }

    /// <summary>
    /// Reads an agent configuration from a configuration section (for example <c>appsettings.json</c> or
    /// environment variables) and binds provider-specific family payloads through the generated provider composition.
    /// </summary>
    /// <param name="configuration">The section holding the definition; its keys are the JSON property names.</param>
    /// <param name="providerComposition">The consuming host's generated provider composition.</param>
    /// <returns>The deserialized configuration, or <see langword="null"/> when the section is empty.</returns>
    public static AgentConfig? Deserialize(
        Microsoft.Extensions.Configuration.IConfiguration configuration,
        ProviderComposition providerComposition)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(providerComposition);
        return configuration.GetChildren().Any()
            ? Deserialize(ConfigurationToJson(configuration).ToJsonString(), providerComposition)
            : null;
    }

    private static JsonNode ConfigurationToJson(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var children = configuration.GetChildren().ToArray();
        if (children.Length == 0)
            return JsonValue.Create(
                (configuration as Microsoft.Extensions.Configuration.IConfigurationSection)?.Value ?? string.Empty)!;

        if (children.All(static child => int.TryParse(child.Key, out _)))
        {
            var array = new JsonArray();
            foreach (var child in children.OrderBy(static child => int.Parse(child.Key)))
                array.Add(ConfigurationToJson(child));
            return array;
        }

        var obj = new JsonObject();
        foreach (var child in children)
            obj[child.Key] = ConfigurationToJson(child);
        return obj;
    }

    /// <summary>
    /// Deserializes one run configuration and binds provider-specific family payloads
    /// through the immutable generated provider composition.
    /// </summary>
    /// <param name="text">The JSON or YAML document.</param>
    /// <param name="providerComposition">The generated provider composition installed by the host.</param>
    /// <param name="format">The document format.</param>
    /// <returns>The deserialized run configuration, or <see langword="null"/> for a null document.</returns>
    /// <exception cref="AgentRunConfigurationException">
    /// A provider key or generated payload contract is missing, or a payload is invalid.
    /// </exception>
    public static AgentRunConfig? DeserializeRunConfig(
        string text,
        ProviderComposition providerComposition,
        HpdConfigFormat format = HpdConfigFormat.Json)
    {
        ArgumentNullException.ThrowIfNull(providerComposition);
        var root = ParseObject(text, format);
        if (root is null)
            return null;

        var payloads = new List<ExtractedPayload>();
        if (GetObject(root, "clients") is { } clients)
            ExtractFamilies(clients, null, null, "clients", payloads);

        var config = JsonSerializer.Deserialize(root.ToJsonString(), HPDJsonContext.Default.AgentRunConfig);
        if (config is null)
            return null;

        config.Clients = BindFamilies(config.Clients, payloads, providerComposition);
        config.ValidateResets();
        return Attach(config, root);
    }

    /// <summary>Deserializes one subagent run configuration and binds provider payloads.</summary>
    public static SubAgentRunConfig? DeserializeSubAgentRunConfig(
        string text,
        ProviderComposition providerComposition,
        HpdConfigFormat format = HpdConfigFormat.Json)
    {
        ArgumentNullException.ThrowIfNull(providerComposition);
        var root = ParseObject(text, format);
        if (root is null)
            return null;

        var payloads = new List<ExtractedPayload>();
        if (GetObject(root, "clients") is { } clients)
            ExtractFamilies(clients, null, null, "clients", payloads);

        var config = JsonSerializer.Deserialize(
            root.ToJsonString(), HPDJsonContext.Default.SubAgentRunConfig);
        if (config is null)
            return null;

        config.Clients = BindFamilies(config.Clients, payloads, providerComposition);
        config.ValidateResets();
        return AttachSubAgent(config, root);
    }

    /// <summary>Serializes typed provider-family payloads through the generated composition.</summary>
    public static string Serialize(
        AgentConfig config,
        ProviderComposition providerComposition,
        HpdConfigFormat format = HpdConfigFormat.Json)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(providerComposition);
        ValidatePortableDefinition(config);
        var root = JsonSerializer.SerializeToNode(config, HPDJsonContext.Default.AgentConfig) as JsonObject
            ?? throw new JsonException("Agent configuration did not serialize to a JSON object.");

        NormalizeProviderProfiles(root, providerComposition);
        if (GetObject(root, "clients") is { } clients)
            InjectFamilies(clients, config.Clients, providerComposition, "clients");
        if (GetArray(root, "providerProfiles") is { } profiles)
        {
            for (var index = 0; index < config.ProviderProfiles.Length; index++)
            {
                var profile = config.ProviderProfiles[index];
                if (profiles[index] is JsonObject profileNode && GetObject(profileNode, "clients") is { } clientsNode)
                    InjectProfile(
                        clientsNode,
                        profile.ProviderKey,
                        profile,
                        providerComposition,
                        $"providerProfiles[{index}].clients");
            }
        }

        return format switch
        {
            HpdConfigFormat.Json => root.ToJsonString(HPDJsonContext.Default.Options),
            HpdConfigFormat.Yaml => HpdConfigSerializer.WriteYaml(root),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };
    }

    /// <summary>Serializes one run configuration and its typed provider payloads.</summary>
    /// <param name="config">The run configuration to serialize.</param>
    /// <param name="providerComposition">The generated provider composition installed by the host.</param>
    /// <param name="format">The output format.</param>
    /// <returns>The serialized JSON or YAML document.</returns>
    /// <exception cref="AgentRunConfigurationException">
    /// A provider key or generated payload contract is missing, or a payload is invalid.
    /// </exception>
    public static string Serialize(
        AgentRunConfig config,
        ProviderComposition providerComposition,
        HpdConfigFormat format = HpdConfigFormat.Json)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(providerComposition);
        ValidatePortableClients("clients", config.Clients);
        var root = JsonSerializer.SerializeToNode(config, HPDJsonContext.Default.AgentRunConfig) as JsonObject
            ?? throw new JsonException("Agent run configuration did not serialize to a JSON object.");

        if (GetObject(root, "clients") is { } clients)
            InjectFamilies(clients, config.Clients, providerComposition, "clients");
        return WriteObject(root, format);
    }

    /// <summary>Serializes one subagent run configuration and its typed provider payloads.</summary>
    public static string Serialize(
        SubAgentRunConfig config,
        ProviderComposition providerComposition,
        HpdConfigFormat format = HpdConfigFormat.Json)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(providerComposition);
        ValidatePortableClients("clients", config.Clients);
        var root = JsonSerializer.SerializeToNode(
            config, HPDJsonContext.Default.SubAgentRunConfig) as JsonObject
            ?? throw new JsonException("Subagent run configuration did not serialize to a JSON object.");

        if (GetObject(root, "clients") is { } clients)
            InjectFamilies(clients, config.Clients, providerComposition, "clients");
        return WriteObject(root, format);
    }

    private static SubAgentRunConfig? AttachSubAgent(
        SubAgentRunConfig? config,
        JsonObject root)
    {
        if (config is null || !Sources.TryGetValue(root, out var source))
            return config;
        foreach (var entry in config.Harnesses)
            entry.SourceLocations = source.Locations;
        foreach (var entry in config.Middlewares)
            entry.SourceLocations = source.Locations;
        if (config.DescendantDefaults is not null)
            foreach (var entry in config.DescendantDefaults.Harnesses)
                entry.SourceLocations = source.Locations;
        return config;
    }

    private static JsonObject? ParseObject(string text, HpdConfigFormat format)
    {
        var document = HpdConfigSerializer.ParseDocument(text, format);
        if (document.Root is null) return null;
        if (document.Root is not JsonObject root) throw new JsonException("Expected a configuration object.");
        Sources.Add(root, new(document.Locations));
        return root;
    }

    // A definition with a process-local member set cannot be serialized; every member marked
    // [ProcessLocal] is checked, with the path that names it.
    private static void ValidatePortableDefinition(AgentConfig config)
    {
        AgentConfigCopies.ThrowIfProcessLocal(config);
        ValidateNoRuntimeResponseFormat("clients", config.Clients);
        for (var index = 0; index < config.ProviderProfiles.Length; index++)
            ValidateNoRuntimeResponseFormat($"providerProfiles[{index}].clients", config.ProviderProfiles[index].Clients);
    }

    private static void ValidatePortableClients(string path, AgentClientsConfigOverrides clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        AgentConfigCopies.ThrowIfProcessLocal(path, clients);
        if (clients.Chat.GetValueOrDefault() is { RuntimeResponseFormat.IsSpecified: true })
            throw AgentConfigCopies.RuntimeOnly(
                $"{path}.{ProviderClientFamily.Chat}.responseFormat", "a runtime response format");
    }

    private static void ValidateNoRuntimeResponseFormat(string path, AgentClientsConfig clients)
    {
        if (clients.Chat is { RuntimeResponseFormat: not null })
            throw AgentConfigCopies.RuntimeOnly(
                $"{path}.{ProviderClientFamily.Chat}.responseFormat", "a runtime response format");
    }

    private static string WriteObject(JsonObject root, HpdConfigFormat format) => format switch
    {
        HpdConfigFormat.Json => root.ToJsonString(HPDJsonContext.Default.Options),
        HpdConfigFormat.Yaml => HpdConfigSerializer.WriteYaml(root),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
    };

    private static AgentClientsConfigOverrides BindFamilies(
        AgentClientsConfigOverrides clients,
        IEnumerable<ExtractedPayload> payloads,
        ProviderComposition composition)
    {
        foreach (var payload in payloads)
        {
            var target = clients.GetFamilyConfig(payload.Family);
            if (target is null)
                continue;
            var providerKey = payload.ProviderKey ?? target.Provider.GetValueOrDefault()?.Key;
            var (providerConfig, options) = BindPayloads(composition, providerKey, payload);
            clients = clients.WithFamilyConfig(
                payload.Family, ProviderClientConfigs.WithBoundPayloads(target, providerConfig, options));
        }
        return clients;
    }

    private static AgentClientsConfig BindFamilies(
        AgentClientsConfig clients,
        IEnumerable<ExtractedPayload> payloads,
        ProviderComposition composition)
    {
        foreach (var payload in payloads)
        {
            var target = clients.GetFamilyConfig(payload.Family);
            if (target is null)
                continue;
            var providerKey = payload.ProviderKey ?? target.Provider?.Key;
            var (providerConfig, options) = BindPayloads(composition, providerKey, payload);
            clients = clients.WithFamilyConfig(
                payload.Family, ProviderClientConfigs.WithBoundPayloads(target, providerConfig, options));
        }
        return clients;
    }

    private static (IProviderConfig? ProviderConfig, object? Options) BindPayloads(
        ProviderComposition composition,
        string? providerKey,
        ExtractedPayload payload)
    {
        IProviderConfig? providerConfig = null;
        object? options = null;
        if (payload.Configuration is not null)
            providerConfig = (IProviderConfig)BindPayload(
                composition, providerKey, payload.Family, ProviderPayloadKind.Configuration,
                payload.Configuration, payload.Path + ".providerConfig");
        if (payload.OperationOptions is not null)
            options = BindPayload(
                composition, providerKey, payload.Family, ProviderPayloadKind.OperationOptions,
                payload.OperationOptions, payload.Path + ".providerOptions");
        return (providerConfig, options);
    }

    private static void InjectProfile(
        JsonObject owner,
        string profileName,
        AgentProviderBackendProfile profile,
        ProviderComposition composition,
        string path)
    {
        foreach (var (name, family) in FamilyNames)
            InjectFamily(owner, name, family, profile.Clients.GetFamilyConfig(family), composition, path, profileName);
    }

    private static void InjectFamilies(
        JsonObject owner,
        AgentClientsConfig clients,
        ProviderComposition composition,
        string path)
    {
        foreach (var (name, family) in FamilyNames)
            InjectFamily(owner, name, family, clients.GetFamilyConfig(family), composition, path);
    }

    private static void InjectFamilies(
        JsonObject owner,
        AgentClientsConfigOverrides clients,
        ProviderComposition composition,
        string path)
    {
        foreach (var (name, family) in FamilyNames)
        {
            if (clients.GetFamilyConfig(family) is not { } layer)
                continue;
            InjectFamily(
                owner, name, family, layer.Provider.GetValueOrDefault()?.Key,
                layer.ProviderConfig.GetValueOrDefault(), ProviderClientConfigs.ProviderOptions(layer),
                composition, path, null);
        }
    }

    private static void InjectFamily(
        JsonObject owner,
        string name,
        ProviderClientFamily family,
        ProviderClientConfig? config,
        ProviderComposition composition,
        string path,
        string? profileName = null)
    {
        if (config is null)
            return;
        InjectFamily(
            owner, name, family, config.Provider?.Key, config.ProviderConfig, GetOperationOptions(config),
            composition, path, profileName);
    }

    private static void InjectFamily(
        JsonObject owner,
        string name,
        ProviderClientFamily family,
        string? configuredProviderKey,
        IProviderConfig? providerConfig,
        object? operationOptions,
        ProviderComposition composition,
        string path,
        string? profileName)
    {
        if (GetObject(owner, name) is not { } familyNode)
            return;
        var providerKey = ResolveProfileProviderKey(
            composition,
            profileName,
            configuredProviderKey,
            $"{path}.{name}.providerKey");
        if (providerConfig is not null)
            familyNode["providerConfig"] = SerializePayload(
                composition,
                providerKey,
                family,
                ProviderPayloadKind.Configuration,
                providerConfig,
                $"{path}.{name}.providerConfig");
        if (operationOptions is not null)
            familyNode["providerOptions"] = SerializePayload(
                composition,
                providerKey,
                family,
                ProviderPayloadKind.OperationOptions,
                operationOptions,
                $"{path}.{name}.providerOptions");
    }

    private static string? ResolvePayloadProviderKey(
        ProviderComposition composition,
        ExtractedPayload payload,
        string? targetProviderKey)
        => ResolveProfileProviderKey(
            composition,
            payload.ProfileProviderKey,
            payload.ProviderKey ?? targetProviderKey,
            payload.Path + ".providerKey");

    private static string? ResolveProfileProviderKey(
        ProviderComposition composition,
        string? profileName,
        string? nestedProviderKey,
        string path)
    {
        if (profileName is null)
            return nestedProviderKey;

        var profileProviderKey = composition.Descriptors.Canonicalize(profileName);
        if (string.IsNullOrWhiteSpace(nestedProviderKey))
            return profileProviderKey;

        var nestedCanonicalKey = composition.Descriptors.Canonicalize(nestedProviderKey);
        if (!StringComparer.Ordinal.Equals(profileProviderKey, nestedCanonicalKey))
            throw new AgentRunConfigurationException(
                "ProviderProfileKeyMismatch",
                path,
                $"Provider profile '{profileName}' resolves to '{profileProviderKey}', but its nested providerKey resolves to '{nestedCanonicalKey}'.",
                profileProviderKey);

        return profileProviderKey;
    }

    private static JsonNode? SerializePayload(
        ProviderComposition composition,
        string? providerKey,
        ProviderClientFamily family,
        ProviderPayloadKind kind,
        object value,
        string path)
    {
        composition.ValidatePayload(providerKey, family, kind, value, path);
        var canonical = composition.Descriptors.Canonicalize(providerKey!);
        composition.Serialization.TryGet(canonical, family, kind, out var contract);
        return JsonSerializer.SerializeToNode(value, contract!.JsonTypeInfo);
    }

    private static object? GetOperationOptions(ProviderClientConfig config) => config switch
    {
        ChatClientConfig chat => chat.ProviderOptions,
        RealtimeClientConfig realtime => realtime.ProviderOptions,
        ImageGenerationClientConfig image => image.ProviderOptions,
        EmbeddingsClientConfig embeddings => embeddings.ProviderOptions,
        TextToSpeechClientConfig tts => tts.ProviderOptions,
        SpeechToTextClientConfig stt => stt.ProviderOptions,
        HostedFilesClientConfig files => files.ProviderOptions,
        DecisionClientConfig decision => decision.ProviderOptions,
        _ => null
    };

    private static object BindPayload(
        ProviderComposition composition,
        string? providerKey,
        ProviderClientFamily family,
        ProviderPayloadKind kind,
        JsonNode node,
        string path)
    {
        if (string.IsNullOrWhiteSpace(providerKey))
            throw new AgentRunConfigurationException(
                "ProviderKeyRequired",
                path,
                $"{path} requires providerKey on the same client-family object.");

        var canonical = composition.Descriptors.Canonicalize(providerKey);
        if (!composition.Serialization.TryGet(canonical, family, kind, out var contract))
            throw new ClientSetupException(new ClientSetupDiagnostic
            {
                Code = "provider.payload_contract_missing",
                Path = path,
                Family = family,
                ProviderKey = canonical,
                Message = $"Provider '{canonical}' does not declare a generated {kind} payload for '{family}'.",
                Guidance = "Install a compatible provider package that declares the required payload contract."
            });

        var value = JsonSerializer.Deserialize(node.ToJsonString(), contract!.JsonTypeInfo)
            ?? throw new ClientSetupException(new ClientSetupDiagnostic
            {
                Code = "provider.payload_invalid",
                Path = path,
                Family = family,
                ProviderKey = canonical,
                Message = $"Provider payload at '{path}' could not be read."
            });
        composition.ValidatePayload(canonical, family, kind, value, path);
        var validation = contract.Validate(value);
        if (!validation.IsValid)
            throw new ClientSetupException(new ClientSetupDiagnostic
            {
                Code = validation.Errors.Count == 1
                    ? validation.Errors[0].Code
                    : "provider.payload_invalid",
                Path = path,
                Family = family,
                ProviderKey = canonical,
                Message = string.Join("; ", validation.Errors.Select(static issue => issue.Message)),
                Issues = validation.Errors
            });
        return value;
    }

    private static List<ExtractedPayload> ExtractPayloads(JsonObject root)
    {
        var result = new List<ExtractedPayload>();
        if (GetObject(root, "clients") is { } clients)
            ExtractFamilies(clients, null, null, "clients", result);
        if (GetArray(root, "providerProfiles") is { } profiles)
        {
            for (var index = 0; index < profiles.Count; index++)
                if (profiles[index] is JsonObject profile && GetObject(profile, "clients") is { } profileClients)
                    ExtractFamilies(
                        profileClients,
                        index,
                        GetString(profile, "providerKey") ?? throw new AgentRunConfigurationException(
                            "ProviderKeyRequired", $"providerProfiles[{index}].providerKey",
                            "Every provider profile requires an explicit providerKey."),
                        $"providerProfiles[{index}].clients",
                        result);
        }
        return result;
    }

    private static void NormalizeProviderProfiles(
        JsonObject root,
        ProviderComposition composition)
    {
        if (GetArray(root, "providerProfiles") is not { } profiles)
            return;

        var identities = new HashSet<(string Provider, string Backend)>();
        for (var index = 0; index < profiles.Count; index++)
        {
            if (profiles[index] is not JsonObject profile)
                continue;
            var providerKey = GetString(profile, "providerKey")
                ?? throw new AgentRunConfigurationException(
                    "ProviderKeyRequired", $"providerProfiles[{index}].providerKey",
                    "Every provider profile requires an explicit providerKey.");
            var backendKey = GetString(profile, "backendKey")
                ?? throw new AgentRunConfigurationException(
                    "BackendKeyRequired", $"providerProfiles[{index}].backendKey",
                    "Every provider profile requires an explicit backendKey.");
            var canonical = composition.Descriptors.Canonicalize(providerKey);
            if (!identities.Add((canonical, backendKey)))
                throw new AgentRunConfigurationException(
                    "DuplicateProviderProfile",
                    $"providerProfiles[{index}]",
                    $"Provider/backend profile '{canonical}/{backendKey}' is already configured.",
                    canonical);
            profile["providerKey"] = canonical;
        }
    }

    private static void ExtractFamilies(
        JsonObject owner,
        int? profileIndex,
        string? profileProviderKey,
        string path,
        List<ExtractedPayload> result)
    {
        foreach (var (name, family) in FamilyNames)
        {
            if (GetObject(owner, name) is not { } familyObject)
                continue;
            var config = Remove(familyObject, "providerConfig");
            var options = Remove(familyObject, "providerOptions");
            if (config is null && options is null)
                continue;
            result.Add(new ExtractedPayload(
                profileIndex,
                profileProviderKey,
                family,
                GetObject(familyObject, "provider") is { } provider
                    ? GetString(provider, "key")
                    : null,
                config,
                options,
                $"{path}.{name}"));
        }
    }

    private static JsonObject? GetObject(JsonObject owner, string name)
        => owner.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value as JsonObject;

    private static JsonArray? GetArray(JsonObject owner, string name)
        => owner.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value as JsonArray;

    private static string? GetString(JsonObject owner, string name)
    {
        var node = owner.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        return node?.GetValue<string>();
    }

    private static JsonNode? Remove(JsonObject owner, string name)
    {
        var key = owner.Select(static pair => pair.Key)
            .FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (key is null)
            return null;
        var node = owner[key]?.DeepClone();
        owner.Remove(key);
        return node;
    }

    private static readonly (string Name, ProviderClientFamily Family)[] FamilyNames =
    [
        ("chat", ProviderClientFamily.Chat),
        ("realtime", ProviderClientFamily.Realtime),
        ("imageGeneration", ProviderClientFamily.ImageGeneration),
        ("embeddings", ProviderClientFamily.Embeddings),
        ("textToSpeech", ProviderClientFamily.TextToSpeech),
        ("speechToText", ProviderClientFamily.SpeechToText),
        ("hostedFiles", ProviderClientFamily.HostedFiles),
        ("voiceActivity", ProviderClientFamily.VoiceActivityDetection),
        ("endOfTurn", ProviderClientFamily.EndOfTurnDetection),
        ("decision", ProviderClientFamily.Decision),
        ("modelCatalog", ProviderClientFamily.ModelCatalog)
    ];

    private sealed record ExtractedPayload(
        int? ProfileIndex,
        string? ProfileProviderKey,
        ProviderClientFamily Family,
        string? ProviderKey,
        JsonNode? Configuration,
        JsonNode? OperationOptions,
        string Path);
}
