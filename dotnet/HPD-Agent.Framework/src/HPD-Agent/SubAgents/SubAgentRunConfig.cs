using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Serialization;

namespace HPD.Agent;

/// <summary>
/// Configures the direct subagent declarations selected by <see cref="Target"/>.
/// </summary>
/// <remarks>
/// Entries are supplied as one collection. One optional <see cref="SubAgentTarget.All"/> entry supplies a shared baseline,
/// and exact targets overlay that baseline without affecting sibling declarations.
/// </remarks>
public sealed class SubAgentRunConfig : AgentRunConfig
{
    /// <summary>Gets or sets the shared or exact declaration target.</summary>
    public SubAgentTarget Target { get; set; } = SubAgentTarget.All;

    /// <summary>Explicit additional compaction of the initial parent text handoff. Null disables it.</summary>
    public CompactionSpecification? HandoffCompaction { get; set; }

    /// <summary>Explicit settings for further descendants; independent of client-selection depth.</summary>
    public SubAgentRunDefaults? DescendantDefaults { get; set; }

    /// <summary>Gets or sets how far an explicit Chat selection propagates through descendants.</summary>
    public SubAgentClientPropagation ClientPropagation { get; set; } =
        SubAgentClientPropagation.DirectChildren;

    /// <summary>Gets or sets ordinary parent-family inheritance controls for this target.</summary>
    public AgentClientInheritance ClientInheritance { get; set; } = new();

    /// <summary>Gets overlapping explicit Chat propagation scopes, ordered outermost to nearest.</summary>
    public List<SubAgentClientPropagationScope> PropagationScopes { get; set; } = [];
}

/// <summary>One durable explicit Chat selection and its remaining forced-override depth.</summary>
public sealed record SubAgentClientPropagationScope
{
    /// <summary>Gets the selected Chat client configuration.</summary>
    public required ChatClientConfig Client { get; init; }

    /// <summary>Gets the remaining forced-override state.</summary>
    public required SubAgentClientPropagationState Remaining { get; init; }

    /// <summary>Gets the trusted source of the original explicit selection.</summary>
    public required SubAgentClientSelectionSource Source { get; init; }
}

/// <summary>Controls descendant propagation of an explicit subagent Chat selection.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(DirectSubAgentClientPropagation), "direct")]
[JsonDerivedType(typeof(BoundedSubAgentClientPropagation), "bounded")]
[JsonDerivedType(typeof(UnboundedSubAgentClientPropagation), "unbounded")]
public abstract record SubAgentClientPropagation
{
    /// <summary>Applies the selection only to direct children.</summary>
    public static SubAgentClientPropagation DirectChildren { get; } = new DirectSubAgentClientPropagation();

    /// <summary>Applies the selection through the supplied positive number of descendant levels.</summary>
    public static SubAgentClientPropagation ThroughDepth(int depth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        return depth == 1 ? DirectChildren : new BoundedSubAgentClientPropagation(depth);
    }

    /// <summary>Applies the selection to the complete descendant tree.</summary>
    public static SubAgentClientPropagation EntireTree { get; } = new UnboundedSubAgentClientPropagation();
}

/// <summary>Applies an explicit selection to direct children only.</summary>
public sealed record DirectSubAgentClientPropagation : SubAgentClientPropagation;

/// <summary>Applies an explicit selection through a positive number of descendant levels.</summary>
/// <param name="Depth">Number of levels including direct children.</param>
public sealed record BoundedSubAgentClientPropagation(int Depth) : SubAgentClientPropagation;

/// <summary>Applies an explicit selection to every descendant level.</summary>
public sealed record UnboundedSubAgentClientPropagation : SubAgentClientPropagation;

/// <summary>Durable remaining propagation state stored with an admitted child.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(NoSubAgentClientPropagation), "none")]
[JsonDerivedType(typeof(RemainingSubAgentClientPropagation), "bounded")]
[JsonDerivedType(typeof(UnboundedRemainingSubAgentClientPropagation), "unbounded")]
public abstract record SubAgentClientPropagationState;

/// <summary>No client-selection propagation remains.</summary>
public sealed record NoSubAgentClientPropagation : SubAgentClientPropagationState;

/// <summary>A bounded number of further descendant levels remains.</summary>
/// <param name="RemainingDepth">Positive number of remaining levels.</param>
public sealed record RemainingSubAgentClientPropagation(int RemainingDepth) : SubAgentClientPropagationState;

/// <summary>Client selection continues through the entire descendant tree.</summary>
public sealed record UnboundedRemainingSubAgentClientPropagation : SubAgentClientPropagationState;

/// <summary>Identifies the source that won durable subagent Chat selection.</summary>
public enum SubAgentClientSelectionSource
{
    /// <summary>The input-scoped child run selected the client.</summary>
    InputSubAgentRun,
    /// <summary>The child agent definition selected the client.</summary>
    ChildAgentConfig,
    /// <summary>The invoking controller's resolved client selected the client.</summary>
    ControllerResolved
}

/// <summary>Immutable versioned policy required to reconstruct an admitted durable child.</summary>
public sealed record SubAgentExecutionPolicy
{
    /// <summary>The only policy contract understood by this greenfield runtime.</summary>
    public const int CurrentContractVersion = 7;

    /// <summary>Gets the contract version.</summary>
    public required int ContractVersion { get; init; }

    /// <summary>Gets the portable initial child run configuration.</summary>
    public AgentRunConfig? InitialRunConfig { get; init; }

    /// <summary>Gets the provider-aware canonical JSON for the initial run configuration.</summary>
    public required string PortableInitialRunConfig { get; init; }

    /// <summary>Gets portable inherited harness layers applied before the initial run's harness overrides.</summary>
    public List<List<HarnessRunOverride>>? HarnessOverrideLayers { get; init; }

    /// <summary>Explicit handoff preparation captured before child route creation.</summary>
    public CompactionSpecification? HandoffCompaction { get; init; }

    /// <summary>Gets explicitly admitted defaults for subsequent descendants.</summary>
    public SubAgentRunDefaults? DescendantDefaults { get; init; }

    /// <summary>Gets the complete portable client-family selections locked at admission.</summary>
    public required AgentClientsConfig LockedClients { get; init; }

    /// <summary>Gets the provider-aware canonical JSON for the locked client selections.</summary>
    public required string PortableLockedClients { get; init; }

    /// <summary>Gets the winning source for every available locked client family.</summary>
    public required IReadOnlyDictionary<ProviderClientFamily, SubAgentClientSelectionSource> ClientSources { get; init; }

    /// <summary>Gets the authored shared or exact target selected for this execution.</summary>
    public SubAgentTarget? Target { get; init; }

    /// <summary>Gets the resolved source declaration identity frozen for this execution.</summary>
    public SubAgentDeclarationIdentity? ResolvedDeclarationIdentity { get; init; }

    /// <summary>Gets the controller-bounded security authority locked at admission.</summary>
    public required AgentSecurityRunConfig Authority { get; init; }

    /// <summary>Gets the remaining descendant Chat propagation state.</summary>
    public required SubAgentClientPropagationState Propagation { get; init; }

    /// <summary>Gets all overlapping descendant propagation scopes, ordered outermost to nearest.</summary>
    public List<SubAgentClientPropagationScope> PropagationScopes { get; init; } = [];

    /// <summary>Gets provider-aware portable JSON for each propagation scope client.</summary>
    public List<string> PortablePropagationScopes { get; init; } = [];

    /// <summary>Gets the canonical policy fingerprint.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>Creates a validated durable policy from an admitted child run and locked chat selection.</summary>
    public static SubAgentExecutionPolicy Create(
        AgentRunConfig? initialRunConfig,
        AgentClientsConfig lockedClients,
        IReadOnlyDictionary<ProviderClientFamily, SubAgentClientSelectionSource> clientSources,
        AgentSecurityRunConfig authority,
        SubAgentClientPropagationState propagation,
        SubAgentRunDefaults? descendantDefaults = null,
        CompactionSpecification? handoffCompaction = null,
        IReadOnlyList<List<HarnessRunOverride>>? harnessOverrideLayers = null,
        ProviderComposition? composition = null,
        SubAgentTarget? target = null,
        SubAgentDeclarationIdentity? resolvedDeclarationIdentity = null,
        IReadOnlyList<SubAgentClientPropagationScope>? propagationScopes = null)
    {
        ArgumentNullException.ThrowIfNull(lockedClients);
        ArgumentNullException.ThrowIfNull(clientSources);
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(propagation);
        ValidatePortableInitialRun(initialRunConfig);
        ValidateClientSelections(initialRunConfig?.Clients);
        ValidateClientSelections(lockedClients);
        SubAgentCompactionConfiguration.Validate(initialRunConfig?.Compaction?.Automatic?.Compaction);
        var initialSnapshot = initialRunConfig is null && composition is null
            ? SnapshotEmptyInitialRun()
            : SnapshotRunConfig(initialRunConfig ?? new AgentRunConfig(), composition);
        var (lockedSnapshot, portableLockedClients) = SnapshotClients(lockedClients, composition);
        var sourceSnapshot = new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource>(clientSources);
        var authoritySnapshot = authority with
        {
            PermissionOverrides = authority.PermissionOverrides?.Select(static value => value with
            {
                Selector = value.Selector with { }
            }).ToArray(),
            Sandbox = authority.Sandbox with
            {
                Capabilities = authority.Sandbox.Capabilities with
                {
                    Filesystem = authority.Sandbox.Capabilities.Filesystem.Select(static value => value with { }).ToArray()
                }
            }
        };
        var defaults = descendantDefaults?.Snapshot();
        var layers = AgentRunConfigSnapshot.CloneHarnessOverrideLayers(harnessOverrideLayers);
        var scopes = propagationScopes?
            .Select(static scope => scope with
            {
                Client = (ChatClientConfig)ProviderClientConfigSnapshot.Clone(scope.Client)
            })
            .ToList() ?? [];
        var portableScopes = scopes.Select(scope =>
            SnapshotScopeClient(scope.Client, composition)).ToList();
        SubAgentCompactionConfiguration.Validate(handoffCompaction);
        SubAgentCompactionConfiguration.Validate(initialSnapshot.Config!.Compaction?.Automatic?.Compaction);
        var handoff = handoffCompaction is null ? null : JsonSerializer.Deserialize(
            JsonSerializer.Serialize(handoffCompaction, AgentEventJsonContext.Default.CompactionSpecification),
            AgentEventJsonContext.Default.CompactionSpecification);
        var fingerprint = ComputeFingerprint(
            initialSnapshot.PortableJson!,
            portableLockedClients,
            sourceSnapshot,
            authoritySnapshot,
            propagation,
            defaults,
            handoff,
            layers,
            target,
            resolvedDeclarationIdentity,
            scopes,
            portableScopes);
        return new SubAgentExecutionPolicy
        {
            ContractVersion = CurrentContractVersion,
            InitialRunConfig = initialSnapshot.Config,
            PortableInitialRunConfig = initialSnapshot.PortableJson!,
            HarnessOverrideLayers = layers,
            DescendantDefaults = defaults,
            HandoffCompaction = handoff,
            LockedClients = lockedSnapshot,
            PortableLockedClients = portableLockedClients,
            ClientSources = sourceSnapshot,
            Target = target,
            ResolvedDeclarationIdentity = resolvedDeclarationIdentity,
            PropagationScopes = scopes,
            PortablePropagationScopes = portableScopes,
            Authority = authoritySnapshot,
            Propagation = propagation,
            Fingerprint = fingerprint
        };
    }

    internal void Validate()
    {
        if (ContractVersion != CurrentContractVersion ||
            LockedClients.Chat is null ||
            string.IsNullOrWhiteSpace(PortableInitialRunConfig) ||
            string.IsNullOrWhiteSpace(PortableLockedClients))
            throw new InvalidOperationException("subagent_execution_policy_invalid");
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            var config = LockedClients.GetFamilyConfig(family);
            if (config is null)
            {
                if (ClientSources.ContainsKey(family))
                    throw new InvalidOperationException("subagent_execution_policy_invalid");
                continue;
            }
            if (!ClientSources.ContainsKey(family) || HasRuntimeOverride(config))
                throw new InvalidOperationException("subagent_execution_policy_invalid");
        }
        ValidatePropagation(Propagation);
        ValidateClientSelections(InitialRunConfig?.Clients);
        ValidateClientSelections(LockedClients);
        if (PropagationScopes.Count != PortablePropagationScopes.Count)
            throw new InvalidOperationException("subagent_execution_policy_invalid");
        foreach (var scope in PropagationScopes)
        {
            ValidatePropagation(scope.Remaining);
            if (scope.Client.Override is not null)
                throw new InvalidOperationException("subagent_execution_policy_invalid");
        }
        ValidatePortableInitialRun(InitialRunConfig);
        SubAgentCompactionConfiguration.Validate(HandoffCompaction);
        SubAgentCompactionConfiguration.Validate(InitialRunConfig?.Compaction?.Automatic?.Compaction);
        _ = DescendantDefaults?.Snapshot();
        _ = AgentRunConfigSnapshot.CloneHarnessOverrideLayers(HarnessOverrideLayers);
        if (!string.Equals(Fingerprint, ComputeFingerprint(PortableInitialRunConfig, PortableLockedClients,
                ClientSources,
                Authority, Propagation, DescendantDefaults, HandoffCompaction, HarnessOverrideLayers,
                Target, ResolvedDeclarationIdentity, PropagationScopes, PortablePropagationScopes),
                StringComparison.Ordinal))
            throw new InvalidOperationException("subagent_execution_policy_mismatch");
    }

    /// <summary>Restores provider-owned payloads from the durable portable policy.</summary>
    internal SubAgentExecutionPolicy Hydrate(ProviderComposition composition)
    {
        ArgumentNullException.ThrowIfNull(composition);
        Validate();
        var initial = HpdAgentConfigSerializer.DeserializeRunConfig(
            PortableInitialRunConfig,
            composition,
            HpdConfigFormat.Json)
            ?? throw new InvalidOperationException("subagent_execution_policy_invalid");
        initial.HarnessOverrideLayers = AgentRunConfigSnapshot.CloneHarnessOverrideLayers(HarnessOverrideLayers);
        var locked = HpdAgentConfigSerializer.DeserializeRunConfig(
            PortableLockedClients,
            composition,
            HpdConfigFormat.Json)
            ?? throw new InvalidOperationException("subagent_execution_policy_invalid");
        var hydrated = this with
        {
            InitialRunConfig = initial,
            LockedClients = locked.Clients,
            PropagationScopes = PropagationScopes.Select((scope, index) =>
            {
                var client = HpdAgentConfigSerializer.DeserializeRunConfig(
                    PortablePropagationScopes[index],
                    composition,
                    HpdConfigFormat.Json)
                    ?? throw new InvalidOperationException("subagent_execution_policy_invalid");
                return scope with
                {
                    Client = client.Clients.Chat
                        ?? throw new InvalidOperationException("subagent_execution_policy_invalid")
                };
            }).ToList()
        };
        hydrated.Validate();
        return hydrated;
    }

    private static void ValidatePropagation(SubAgentClientPropagationState value)
    {
        if (value is RemainingSubAgentClientPropagation bounded && bounded.RemainingDepth < 1)
            throw new InvalidOperationException("subagent_execution_policy_invalid");
        if (value is not (NoSubAgentClientPropagation or RemainingSubAgentClientPropagation or
            UnboundedRemainingSubAgentClientPropagation))
            throw new InvalidOperationException("subagent_execution_policy_invalid");
    }

    private static void ValidateClientSelections(AgentClientsConfig? clients)
    {
        if (clients is null)
            return;
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            var config = clients.GetFamilyConfig(family);
            if (config is null)
                continue;
            if (config.Provider?.Authentication is ExplicitApiKeyProviderAuthentication)
                throw new InvalidOperationException(
                    $"subagent_credential_reference_not_portable:{family}: the {family} client uses a literal API key " +
                    "(for example WithOpenAI(model, apiKey)), which is runtime-only and cannot be captured for a subagent. " +
                    "Use a secret reference such as WithOpenAI(model) with OPENAI_API_KEY, or give the subagent its own portable selection.");
            if (config.CustomHeaders is { Count: > 0 } headers)
                foreach (var header in headers)
                {
                    if (!IsSafeCustomHeader(header.Key, header.Value))
                        throw new InvalidOperationException(
                            $"subagent_custom_header_not_portable:{family}:{header.Key}");
                }
        }
    }

    private static bool IsSafeCustomHeader(string name, string value) =>
        value.Length <= 512 &&
        !value.Any(char.IsControl) &&
        SafeCustomHeaderNames.Contains(name);

    private static readonly HashSet<string> SafeCustomHeaderNames = new(
        ["User-Agent", "OpenAI-Beta", "anthropic-version", "HTTP-Referer", "X-Title", "api-version"],
        StringComparer.OrdinalIgnoreCase);

    private static string ComputeFingerprint(
        string portableInitialRunConfig,
        string portableLockedClients,
        IReadOnlyDictionary<ProviderClientFamily, SubAgentClientSelectionSource> clientSources,
        AgentSecurityRunConfig authority,
        SubAgentClientPropagationState propagation,
        SubAgentRunDefaults? descendantDefaults,
        CompactionSpecification? handoffCompaction,
        IReadOnlyList<List<HarnessRunOverride>>? harnessOverrideLayers,
        SubAgentTarget? target,
        SubAgentDeclarationIdentity? resolvedDeclarationIdentity,
        IReadOnlyList<SubAgentClientPropagationScope> propagationScopes,
        IReadOnlyList<string> portablePropagationScopes)
    {
        var propagationValue = propagation switch
        {
            NoSubAgentClientPropagation => "none",
            RemainingSubAgentClientPropagation bounded => $"bounded:{bounded.RemainingDepth}",
            UnboundedRemainingSubAgentClientPropagation => "unbounded",
            _ => throw new InvalidOperationException("subagent_execution_policy_invalid")
        };
        var sources = string.Join(',', clientSources.OrderBy(static pair => pair.Key)
            .Select(static pair => $"{pair.Key}:{pair.Value}"));
        var lockedAuthority = JsonSerializer.Serialize(authority, AgentEventJsonContext.Default.AgentSecurityRunConfig);
        var harnessLayers = JsonSerializer.Serialize(harnessOverrideLayers,
            AgentEventJsonContext.Default.ListListHarnessRunOverride);
        var canonical = string.Join('|',
            "hpd.subagent.execution-policy.v7",
            portableInitialRunConfig,
            portableLockedClients,
            sources,
            lockedAuthority,
            propagationValue,
            JsonSerializer.Serialize(descendantDefaults, AgentEventJsonContext.Default.SubAgentRunDefaults),
            JsonSerializer.Serialize(handoffCompaction, AgentEventJsonContext.Default.CompactionSpecification),
            harnessLayers,
            target?.CanonicalKey ?? "none",
            resolvedDeclarationIdentity?.CanonicalValue ?? "none",
            string.Join('\n', propagationScopes.Select(static scope =>
                $"{scope.Source}:{PropagationKey(scope.Remaining)}")),
            string.Join('\n', portablePropagationScopes));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string PropagationKey(SubAgentClientPropagationState value) => value switch
    {
        NoSubAgentClientPropagation => "none",
        RemainingSubAgentClientPropagation bounded => $"bounded:{bounded.RemainingDepth}",
        UnboundedRemainingSubAgentClientPropagation => "unbounded",
        _ => throw new InvalidOperationException("subagent_execution_policy_invalid")
    };

    private static string SnapshotScopeClient(
        ChatClientConfig client,
        ProviderComposition? composition)
    {
        var config = new AgentRunConfig { Clients = new AgentClientsConfig { Chat = client } };
        if (composition is not null)
            return HpdAgentConfigSerializer.Serialize(config, composition);
        if (HasProviderPayload(client))
            throw new InvalidOperationException("subagent_provider_composition_required");
        return JsonSerializer.Serialize(config, AgentEventJsonContext.Default.AgentRunConfig);
    }

    internal static AgentClientsConfig CloneClients(AgentClientsConfig source)
    {
        var clone = new AgentClientsConfig { Transport = source.Transport };
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
            if (source.GetFamilyConfig(family) is { } config)
            {
                var snapshot = ProviderClientConfigSnapshot.Clone(config);
                snapshot.CustomHeaders = snapshot.CustomHeaders is null
                    ? null
                    : snapshot.CustomHeaders.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                clone.SetFamilyConfig(family, snapshot);
            }
        return clone;
    }

    internal AgentClientsConfig ApplyLockedSelections(AgentClientsConfig requested)
    {
        if (requested.Transport is not AgentModelTransportMode.Auto && requested.Transport != LockedClients.Transport)
            throw new InvalidOperationException("subagent_locked_client_override_forbidden");
        var result = new AgentClientsConfig { Transport = LockedClients.Transport };
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            var locked = LockedClients.GetFamilyConfig(family);
            var turn = requested.GetFamilyConfig(family);
            if (turn is not null && HasRuntimeOverride(turn))
                throw new InvalidOperationException("subagent_locked_client_override_forbidden");
            if (locked is null)
            {
                if (turn is not null)
                    throw new InvalidOperationException("subagent_locked_client_override_forbidden");
                continue;
            }
            var merged = turn is null
                ? ProviderClientConfigSnapshot.Clone(locked)
                : ProviderClientConfigSnapshot.Clone(turn);
            if (turn is not null && !HasSameSelection(locked, turn))
                throw new InvalidOperationException("subagent_locked_client_override_forbidden");
            merged.Provider = ProviderClientConfigSnapshot.CloneProviderReference(locked.Provider);
            merged.ModelName = locked.ModelName;
            merged.Endpoint = locked.Endpoint;
            merged.CustomHeaders = locked.CustomHeaders is null
                ? null
                : new Dictionary<string, string>(locked.CustomHeaders, StringComparer.OrdinalIgnoreCase);
            merged.ProviderConfig = locked.ProviderConfig;
            merged.AuthenticationIsInherited =
                ClientSources.TryGetValue(family, out var source) &&
                source is not SubAgentClientSelectionSource.InputSubAgentRun;
            result.SetFamilyConfig(family, merged);
        }
        return result;
    }

    private static SnapshotResult<AgentRunConfig> SnapshotRunConfig(
        AgentRunConfig config,
        ProviderComposition? composition)
    {
        config.Compaction ??= new CompactionRunPolicy();
        if (composition is not null)
        {
            var portable = HpdAgentConfigSerializer.Serialize(config, composition);
            var snapshot = HpdAgentConfigSerializer.DeserializeRunConfig(portable, composition)
                ?? throw new InvalidOperationException("subagent_run_config_not_portable");
            snapshot.HarnessOverrideLayers =
                AgentRunConfigSnapshot.CloneHarnessOverrideLayers(config.HarnessOverrideLayers);
            return new SnapshotResult<AgentRunConfig>(snapshot, portable);
        }

        if (HasProviderPayload(config.Clients))
            throw new InvalidOperationException("subagent_provider_composition_required");
        var generic = JsonSerializer.Serialize(config, AgentEventJsonContext.Default.AgentRunConfig);
        var genericSnapshot = JsonSerializer.Deserialize(
            generic,
            AgentEventJsonContext.Default.AgentRunConfig)
            ?? throw new InvalidOperationException("subagent_run_config_not_portable");
        genericSnapshot.HarnessOverrideLayers =
            AgentRunConfigSnapshot.CloneHarnessOverrideLayers(config.HarnessOverrideLayers);
        return new SnapshotResult<AgentRunConfig>(genericSnapshot, generic);
    }

    private static (AgentClientsConfig Snapshot, string PortableJson) SnapshotClients(
        AgentClientsConfig clients,
        ProviderComposition? composition)
    {
        if (composition is null)
        {
            if (HasProviderPayload(clients))
                throw new InvalidOperationException("subagent_provider_composition_required");
            var clone = CloneClients(clients);
            return (clone, JsonSerializer.Serialize(
                new AgentRunConfig { Clients = clone },
                AgentEventJsonContext.Default.AgentRunConfig));
        }
        var config = SnapshotRunConfig(new AgentRunConfig { Clients = clients }, composition);
        return (config.Config!.Clients, config.PortableJson!);
    }

    private static SnapshotResult<AgentRunConfig> SnapshotEmptyInitialRun()
    {
        var config = new AgentRunConfig { Compaction = new CompactionRunPolicy() };
        return new SnapshotResult<AgentRunConfig>(
            config,
            JsonSerializer.Serialize(config, AgentEventJsonContext.Default.AgentRunConfig));
    }

    private static bool HasProviderPayload(AgentClientsConfig clients)
    {
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
            if (clients.GetFamilyConfig(family) is { } config && HasProviderPayload(config))
                return true;
        return false;
    }

    private sealed record SnapshotResult<T>(T? Config, string? PortableJson);

    private static bool HasSameSelection(ProviderClientConfig left, ProviderClientConfig right)
    {
        static string Authentication(ProviderReference? provider) => provider?.Authentication switch
        {
            null => "",
            ApiKeyProviderAuthentication value => $"api-key:{value.SecretKey}",
            OAuthProviderAuthentication value => string.Join(':', "oauth", value.AccountId,
                value.AuthorizationProfile, value.StoreKey,
                value.Scopes is null ? "" : string.Join(',', value.Scopes)),
            ExternalIdentityProviderAuthentication value => $"external:{value.CredentialName}",
            AnonymousProviderAuthentication => "anonymous",
            _ => "nonportable"
        };
        static string Headers(Dictionary<string, string>? headers) => headers is null
            ? ""
            : string.Join('\n', headers.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static pair => $"{pair.Key}:{pair.Value}"));
        return left.GetType() == right.GetType() &&
            (right.Provider is null ||
             string.Equals(left.Provider?.Key, right.Provider.Key, StringComparison.Ordinal) &&
             string.Equals(left.Provider?.Backend, right.Provider.Backend, StringComparison.Ordinal) &&
             string.Equals(Authentication(left.Provider), Authentication(right.Provider), StringComparison.Ordinal)) &&
            (right.ModelName is null || string.Equals(left.ModelName, right.ModelName, StringComparison.Ordinal)) &&
            (right.Endpoint is null || string.Equals(left.Endpoint, right.Endpoint, StringComparison.Ordinal)) &&
            (right.CustomHeaders is null || string.Equals(Headers(left.CustomHeaders), Headers(right.CustomHeaders), StringComparison.Ordinal));
    }

    internal static bool HasRuntimeOverride(ProviderClientConfig config) => config switch
    {
        ChatClientConfig value => value.Override is not null,
        RealtimeClientConfig value => value.Override is not null,
        ImageGenerationClientConfig value => value.Override is not null,
        EmbeddingsClientConfig value => value.Override is not null,
        TextToSpeechClientConfig value => value.Override is not null,
        SpeechToTextClientConfig value => value.Override is not null,
        HostedFilesClientConfig value => value.Override is not null,
        VoiceActivityClientConfig => false,
        EndOfTurnClientConfig => false,
        _ => true
    };

    internal static bool HasProviderPayload(ProviderClientConfig config) =>
        config.ProviderConfig is not null || config switch
        {
            ChatClientConfig value => value.ProviderOptions is not null,
            RealtimeClientConfig value => value.ProviderOptions is not null,
            ImageGenerationClientConfig value => value.ProviderOptions is not null,
            EmbeddingsClientConfig value => value.ProviderOptions is not null,
            TextToSpeechClientConfig value => value.ProviderOptions is not null,
            SpeechToTextClientConfig value => value.ProviderOptions is not null,
            HostedFilesClientConfig value => value.ProviderOptions is not null,
            _ => false
        };

    private static void ValidatePortableInitialRun(AgentRunConfig? runConfig)
    {
        if (runConfig is null)
            return;
        if (runConfig.RuntimeMiddleware is { Count: > 0 } ||
            runConfig.RuntimeTools is { Count: > 0 } ||
            runConfig.RuntimeToolMode is not null ||
            runConfig.Evaluations is not null ||
            runConfig.Streaming?.Callback is not null ||
            runConfig.Context?.ToolInstances is { Count: > 0 } ||
            runConfig.Tools?.Additional is { Count: > 0 } ||
            runConfig.BackgroundResponses?.ContinuationToken is not null)
            throw new InvalidOperationException("subagent_run_config_not_portable");
    }
}

/// <summary>Controls client inheritance for HPD MultiAgent nodes and specialized roles.</summary>
public sealed record AgentClientInheritance
{
    public ClientFamilyInheritanceMode Chat { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode Realtime { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode ImageGeneration { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode Embeddings { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode TextToSpeech { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode SpeechToText { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode HostedFiles { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode VoiceActivityDetection { get; init; } = ClientFamilyInheritanceMode.UseOwn;
    public ClientFamilyInheritanceMode EndOfTurnDetection { get; init; } = ClientFamilyInheritanceMode.UseOwn;
}
