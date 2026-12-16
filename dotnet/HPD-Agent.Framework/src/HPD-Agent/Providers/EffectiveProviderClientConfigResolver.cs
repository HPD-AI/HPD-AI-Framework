using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HPD.Agent.Providers;

/// <summary>Resolves profile, agent, and run layers into one immutable provider-client snapshot.</summary>
internal sealed class EffectiveProviderClientConfigResolver
{
    private readonly ProviderComposition _composition;
    private readonly IProviderAuthenticationDefaults? _defaults;

    /// <summary>Initializes the authoritative provider-client resolver.</summary>
    /// <param name="composition">The immutable generated provider composition.</param>
    /// <param name="defaults">The host's default authentication per backend, consulted before the declared default.</param>
    public EffectiveProviderClientConfigResolver(
        ProviderComposition composition,
        IProviderAuthenticationDefaults? defaults = null)
    {
        _composition = composition ?? throw new ArgumentNullException(nameof(composition));
        _defaults = defaults;
    }

    internal ProviderComposition Composition => _composition;

    /// <summary>Resolves one family without acquiring credentials or performing network work.</summary>
    public EffectiveProviderClientConfig Resolve(
        AgentConfig agent,
        ProviderClientFamily family,
        AgentClientsConfigOverrides? runClients = null,
        AgentProviderProfileIndex? profileIndex = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var agentFamily = agent.Clients.GetFamilyConfig(family);
        var runFamily = runClients?.GetFamilyConfig(family);
        var explicitDraft = runFamily?.Provider.GetValueOrDefault() ?? agentFamily?.Provider;
        AgentProviderBackendProfile? profile;
        ProviderReference draft;

        if (explicitDraft is not null)
        {
            draft = explicitDraft;
            var provider = _composition.Descriptors.Canonicalize(draft.Key);
            var backend = CompleteBackend(provider, draft.Backend, family);
            profile = (profileIndex ??= AgentProviderProfileIndex.Create(agent, _composition))
                .FindProfile(new ProviderBackendIdentity(provider, backend));
        }
        else
        {
            profileIndex ??= AgentProviderProfileIndex.Create(agent, _composition);
            if (!profileIndex.TryGetDefault(family, out var selectedDefault))
                throw Error("ProviderDefaultRequired", $"providerDefaults.{family}",
                    $"Client family '{family}' requires a provider or client. Configure one on the agent or for this run.",
                    family: family);
            var provider = selectedDefault.ProviderKey;
            var backend = CompleteBackend(provider, selectedDefault.BackendKey, family);
            profile = profileIndex.FindProfile(new ProviderBackendIdentity(provider, backend))
                ?? throw Error("ProviderProfileRequired", $"providerProfiles.{provider}.{backend}",
                    $"Default provider/backend '{provider}/{backend}' requires a matching profile.", provider);
            draft = profile.Clients.GetFamilyConfig(family)?.Provider ?? new ProviderReference
            {
                Key = provider,
                Backend = backend
            };
        }

        var canonicalProvider = _composition.Descriptors.Canonicalize(draft.Key);
        var canonicalBackend = CompleteBackend(canonicalProvider, draft.Backend, family);
        var authentication = CompleteAuthentication(canonicalProvider, canonicalBackend, family, draft.Authentication);
        var selectedIdentity = new ProviderBackendIdentity(canonicalProvider, canonicalBackend);
        var provenance = ImmutableDictionary.CreateBuilder<string, ProviderConfigurationLayer>(StringComparer.Ordinal);

        ProviderClientConfig? effective = null;
        ApplyCompatible(profile?.Clients.GetFamilyConfig(family) is { } profileFamily ? ProviderClientConfigs.FromDefinition(profileFamily) : null, ProviderConfigurationLayer.Profile);
        ApplyCompatible(agentFamily is null ? null : ProviderClientConfigs.FromDefinition(agentFamily), ProviderConfigurationLayer.Agent);
        // A run that names no authentication of its own uses credentials configured elsewhere (the agent's, a
        // profile's, or a default). It cannot send them anywhere but where they would otherwise go. A run layer
        // whose authentication the framework inherited from a parent was checked where it was inherited.
        if (runFamily is not null && runFamily.Provider.GetValueOrDefault()?.Authentication is null)
            EnsureCredentialDestinationUnchanged(
                runFamily, effective?.Endpoint, effective?.ProviderConfig,
                canonicalProvider, family, authentication);
        ApplyCompatible(runFamily, ProviderConfigurationLayer.Run);
        effective ??= ProviderClientConfigs.Create(family);

        var headers = effective.CustomHeaders is null
            ? ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
            : effective.CustomHeaders.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
        RejectCredentialHeaders(headers, canonicalProvider, family);
        var providerPayload = SnapshotPayload(
            canonicalProvider, family, ProviderPayloadKind.Configuration, effective.ProviderConfig);
        var operationPayload = SnapshotPayload(
            canonicalProvider, family, ProviderPayloadKind.OperationOptions, ProviderClientConfigs.ProviderOptions(effective));
        var familyDefaults = SnapshotFamilyDefaults(effective);
        var manifestRevision = ComputeHash(string.Join('|',
            canonicalProvider,
            canonicalBackend,
            string.Join(',', _composition.Fragments.Select(fragment => fragment.OwnerAssembly ?? "dynamic"))));
        var stableReference = GetStableAuthenticationIdentity(authentication);
        var scopes = authentication is OAuthProviderAuthentication oauth
            ? (oauth.Scopes ?? []).Where(static value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal).OrderBy(static value => value, StringComparer.Ordinal).ToImmutableArray()
            : ImmutableArray<string>.Empty;
        var effectiveAuthentication = new EffectiveProviderAuthentication
        {
            Configuration = ProviderClientConfigSnapshot.CloneAuthentication(authentication),
            Kind = GetKind(authentication),
            StableReferenceIdentity = stableReference,
            Scopes = scopes,
            AuthorizationProfile = (authentication as OAuthProviderAuthentication)?.AuthorizationProfile,
            AuthorizationStoreIdentity = (authentication as OAuthProviderAuthentication)?.StoreKey
        };
        var endpoint = string.IsNullOrWhiteSpace(effective.Endpoint) ? null : new Uri(effective.Endpoint, UriKind.Absolute);
        var fingerprint = ComputeHash(string.Join('|', canonicalProvider, canonicalBackend, family,
            effective.ModelName, endpoint?.AbsoluteUri, stableReference,
            providerPayload.Fingerprint, operationPayload.Fingerprint,
            JsonSerializer.Serialize(familyDefaults, ProviderFingerprintJsonContext.Default.ProviderFamilyDefaultsSnapshot),
            string.Join(';', headers.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static pair => $"{pair.Key}={pair.Value}"))));

        return new EffectiveProviderClientConfig
        {
            Provider = new ResolvedProviderSelection
            {
                Backend = selectedIdentity,
                Authentication = effectiveAuthentication
            },
            Family = family,
            ModelName = effective.ModelName,
            Endpoint = endpoint,
            CustomHeaders = headers,
            ProviderConfiguration = providerPayload,
            FamilyOperation = operationPayload,
            FamilyDefaults = familyDefaults,
            Provenance = new ProviderConfigurationProvenance { Fields = provenance.ToImmutable() },
            ProviderManifestRevision = manifestRevision,
            ConstructionFingerprint = fingerprint
        };

        void ApplyCompatible(IProviderClientConfigOverrides? layer, ProviderConfigurationLayer source)
        {
            if (layer is null || !IsCompatible(layer.Provider.GetValueOrDefault(), selectedIdentity))
                return;
            // Both sides name the provider by its canonical key, so an alias never reads as a provider switch.
            if (layer.Provider.GetValueOrDefault() is { } named)
                layer = ProviderClientConfigs.WithProvider(layer, named with { Key = canonicalProvider });
            effective = ProviderClientConfigs.Apply(layer, effective, family, $"clients.{family}");
            foreach (var member in layer.SpecifiedMembers())
                if (member is not (nameof(ChatClientConfig.Override) or nameof(ChatClientConfig.ConfigureOptions) or "AuthenticationIsInherited" or "ProviderOptions"))
                    provenance[member] = source;
        }
    }

    /// <summary>
    /// Refuses a run-supplied overlay that would send inherited credentials somewhere else: an overlay that names
    /// no provider keeps <paramref name="inherited"/>'s credentials, so it may not change their endpoint or
    /// provider configuration.
    /// </summary>
    internal void EnsureRunOverlayKeepsCredentialDestination(
        EffectiveProviderClientConfig inherited,
        IProviderClientConfigOverrides runOverlay)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(runOverlay);
        if (runOverlay.Provider.GetValueOrDefault() is not null)
            return;
        var providerKey = inherited.Provider.Backend.ProviderKey;
        if (inherited.Provider.Authentication.Configuration is AnonymousProviderAuthentication)
            return;
        if (runOverlay.Endpoint.GetValueOrDefault() is { } endpoint && !SameEndpoint(endpoint, inherited.Endpoint?.AbsoluteUri))
            throw RunDestinationError(inherited.Family, providerKey, "endpoint");
        if (runOverlay.ProviderConfig.GetValueOrDefault() is { } providerConfig &&
            SnapshotPayload(providerKey, inherited.Family, ProviderPayloadKind.Configuration, providerConfig)
                .Fingerprint != inherited.ProviderConfiguration.Fingerprint)
            throw RunDestinationError(inherited.Family, providerKey, "providerConfig");
    }

    private void EnsureCredentialDestinationUnchanged(
        IProviderClientConfigOverrides runLayer,
        string? currentEndpoint,
        IProviderConfig? currentProviderConfig,
        string providerKey,
        ProviderClientFamily family,
        ProviderAuthentication authentication)
    {
        // Anonymous access carries no secret, so there is nothing to keep bound.
        if (authentication is AnonymousProviderAuthentication)
            return;
        if (runLayer.Endpoint.GetValueOrDefault() is { } endpoint && !SameEndpoint(endpoint, currentEndpoint))
            throw RunDestinationError(family, providerKey, "endpoint");
        if (runLayer.ProviderConfig.GetValueOrDefault() is { } requestedConfig && !ReferenceEquals(requestedConfig, currentProviderConfig))
        {
            var current = currentProviderConfig is null
                ? null
                : SnapshotPayload(providerKey, family, ProviderPayloadKind.Configuration, currentProviderConfig).Fingerprint;
            var requested = SnapshotPayload(providerKey, family, ProviderPayloadKind.Configuration, requestedConfig).Fingerprint;
            if (!string.Equals(current, requested, StringComparison.Ordinal))
                throw RunDestinationError(family, providerKey, "providerConfig");
        }
    }

    private static bool SameEndpoint(string requested, string? current)
    {
        if (current is null)
            return false;
        return Uri.TryCreate(requested, UriKind.Absolute, out var left) &&
            Uri.TryCreate(current, UriKind.Absolute, out var right)
            ? string.Equals(left.AbsoluteUri, right.AbsoluteUri, StringComparison.Ordinal)
            : string.Equals(requested, current, StringComparison.Ordinal);
    }

    private static AgentRunConfigurationException RunDestinationError(
        ProviderClientFamily family,
        string providerKey,
        string field) => Error(
            field == "endpoint" ? "RunEndpointRequiresAuthentication" : "RunProviderConfigRequiresAuthentication",
            $"clients.{family}.{field}",
            field == "endpoint"
                ? $"This run sets an endpoint for '{family}' but names no authentication of its own. A run that sends " +
                  "requests elsewhere must name its own authentication; the configured credentials stay with the endpoint they were configured for."
                : $"This run changes the provider configuration for '{family}' but names no authentication of its own. " +
                  "Provider configuration can change where requests go, so a run that changes it must name its own authentication.",
            providerKey,
            family);

    /// <summary>
    /// Layers a child's selection over a resolved parent selection. A layer that names a provider replaces the parent's
    /// selection; one that names none keeps the parent's provider and overrides members. Credentials the framework
    /// inherited from a parent (<paramref name="parentAuthenticationIsInherited"/>) were bound to the parent's destination
    /// when they were inherited; nothing layered over them afterwards may move them.
    /// </summary>
    internal static ProviderClientConfig OverlayResolvedInheritance(
        ProviderClientConfig resolvedParent,
        bool parentAuthenticationIsInherited,
        IProviderClientConfigOverrides childOverlay)
    {
        ArgumentNullException.ThrowIfNull(resolvedParent);
        ArgumentNullException.ThrowIfNull(childOverlay);
        var family = ProviderClientConfigs.FamilyOf(resolvedParent);
        if (childOverlay.Provider.GetValueOrDefault() is not null)
            return ProviderClientConfigs.Apply(childOverlay, null, family, $"clients.{family}");
        EnsureInheritedDestinationKept(resolvedParent, parentAuthenticationIsInherited, childOverlay);
        return ProviderClientConfigs.Apply(childOverlay, resolvedParent, family, $"clients.{family}");
    }

    /// <summary>Refuses an overlay that would move credentials the framework inherited from a parent to another destination.</summary>
    internal static void EnsureInheritedDestinationKept(
        ProviderClientConfig resolvedParent,
        bool parentAuthenticationIsInherited,
        IProviderClientConfigOverrides childOverlay)
    {
        if (!parentAuthenticationIsInherited ||
            resolvedParent.Provider?.Authentication is null or AnonymousProviderAuthentication)
            return;
        var family = ProviderClientConfigs.FamilyOf(resolvedParent);
        if (childOverlay.Endpoint.GetValueOrDefault() is { } endpoint && !SameEndpoint(endpoint, resolvedParent.Endpoint))
            throw RunDestinationError(family, resolvedParent.Provider.Key, "endpoint");
        if (childOverlay.ProviderConfig.GetValueOrDefault() is { } providerConfig &&
            !ReferenceEquals(providerConfig, resolvedParent.ProviderConfig))
            throw RunDestinationError(family, resolvedParent.Provider.Key, "providerConfig");
    }

    /// <summary>Refuses a higher run layer that would move credentials a lower run layer inherited from a parent to another destination.</summary>
    internal static void EnsureInheritedDestinationKept(
        ProviderClientFamily family,
        IProviderClientConfigOverrides lower,
        IProviderClientConfigOverrides higher)
    {
        if (!ProviderClientConfigs.IsAuthenticationInherited(lower) || higher.Provider.GetValueOrDefault() is not null ||
            lower.Provider.GetValueOrDefault() is not { Authentication: not null and not AnonymousProviderAuthentication } provider)
            return;
        if (higher.Endpoint.GetValueOrDefault() is { } endpoint && !SameEndpoint(endpoint, lower.Endpoint.GetValueOrDefault()))
            throw RunDestinationError(family, provider.Key, "endpoint");
        if (higher.ProviderConfig.GetValueOrDefault() is { } providerConfig &&
            !ReferenceEquals(providerConfig, lower.ProviderConfig.GetValueOrDefault()))
            throw RunDestinationError(family, provider.Key, "providerConfig");
    }

    /// <summary>Restores one fully resolved provider selection to portable authoring form.</summary>
    internal ProviderClientConfig ToAuthoringConfig(EffectiveProviderClientConfig effective)
    {
        ArgumentNullException.ThrowIfNull(effective);
        var providerKey = effective.Provider.Backend.ProviderKey;
        var provider = new ProviderReference
        {
            Key = providerKey,
            Backend = effective.Provider.Backend.BackendKey,
            Authentication = ProviderClientConfigSnapshot.CloneAuthentication(
                effective.Provider.Authentication.Configuration)
        };
        var endpoint = effective.Endpoint?.AbsoluteUri;
        var headers = effective.CustomHeaders.Count == 0
            ? null
            : effective.CustomHeaders.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
        var providerConfig = RestorePayload(
            providerKey, effective.ProviderConfiguration, effective.Family, ProviderPayloadKind.Configuration) as IProviderConfig;
        var options = RestorePayload(
            providerKey, effective.FamilyOperation, effective.Family, ProviderPayloadKind.OperationOptions);

        var defaults = effective.FamilyDefaults;
        ProviderClientConfig target = effective.Family switch
        {
            ProviderClientFamily.Chat => new ChatClientConfig
            {
                Temperature = defaults.Temperature,
                TopP = defaults.TopP,
                TopK = defaults.TopK,
                MaxOutputTokens = defaults.MaxOutputTokens,
                FrequencyPenalty = defaults.FrequencyPenalty,
                PresencePenalty = defaults.PresencePenalty,
                Seed = defaults.Seed,
                StopSequences = defaults.StopSequences.IsDefault ? null : defaults.StopSequences,
                Reasoning = defaults.ReasoningEffort is null && defaults.ReasoningOutput is null
                    ? null
                    : new ReasoningOptions { Effort = defaults.ReasoningEffort, Output = defaults.ReasoningOutput }
            },
            ProviderClientFamily.Realtime => new RealtimeClientConfig
            {
                Voice = defaults.VoiceId,
                MaxOutputTokens = defaults.MaxOutputTokens,
                OutputModalities = defaults.OutputModalities.IsDefault ? null : defaults.OutputModalities,
                OutputAudioFormat = defaults.MediaType is null && defaults.SampleRate is null
                    ? null
                    : new RealtimeAudioFormatRunConfig { MediaType = defaults.MediaType, SampleRate = defaults.SampleRate },
                Transcription = defaults.TranscriptionModel is null &&
                    defaults.TranscriptionLanguage is null &&
                    defaults.TranscriptionPrompt is null
                    ? null
                    : new RealtimeTranscriptionRunConfig
                    {
                        ModelName = defaults.TranscriptionModel,
                        SpeechLanguage = defaults.TranscriptionLanguage,
                        Prompt = defaults.TranscriptionPrompt
                    }
            },
            ProviderClientFamily.ImageGeneration => new ImageGenerationClientConfig
            {
                Count = defaults.Count,
                StreamingCount = defaults.StreamingCount,
                MediaType = defaults.MediaType,
                ImageSize = defaults.Width is null && defaults.Height is null
                    ? null
                    : new ImageSizeRunConfig { Width = defaults.Width ?? 0, Height = defaults.Height ?? 0 }
            },
            ProviderClientFamily.Embeddings => new EmbeddingsClientConfig { Dimensions = defaults.Dimensions },
            ProviderClientFamily.TextToSpeech => new TextToSpeechClientConfig
            {
                VoiceId = defaults.VoiceId,
                Language = defaults.Language,
                AudioFormat = defaults.AudioFormat,
                Speed = defaults.Speed,
                Pitch = defaults.Pitch,
                Volume = defaults.Volume
            },
            ProviderClientFamily.SpeechToText => new SpeechToTextClientConfig
            {
                SpeechLanguage = defaults.SpeechLanguage,
                SpeechSampleRate = defaults.SampleRate,
                TextLanguage = defaults.TextLanguage
            },
            ProviderClientFamily.HostedFiles => new HostedFilesClientConfig
            {
                Scope = defaults.Scope,
                Purpose = defaults.Purpose,
                Limit = defaults.Limit
            },
            var other => ProviderClientConfigs.Create(other)
        };
        target = target with
        {
            Provider = provider,
            ModelName = effective.ModelName,
            Endpoint = endpoint,
            CustomHeaders = headers,
            ProviderConfig = providerConfig
        };
        return ProviderClientConfigs.WithProviderOptions(target, options);
    }

    private static ProviderFamilyDefaultsSnapshot SnapshotFamilyDefaults(ProviderClientConfig config) => config switch
    {
        ChatClientConfig value => EmptyDefaults() with
        {
            Temperature = value.Temperature, TopP = value.TopP, TopK = value.TopK,
            MaxOutputTokens = value.MaxOutputTokens, FrequencyPenalty = value.FrequencyPenalty,
            PresencePenalty = value.PresencePenalty, Seed = value.Seed,
            StopSequences = value.StopSequences ?? ImmutableArray<string>.Empty,
            ReasoningEffort = value.Reasoning?.Effort, ReasoningOutput = value.Reasoning?.Output
        },
        TextToSpeechClientConfig value => EmptyDefaults() with
        { VoiceId = value.VoiceId, Language = value.Language, MediaType = value.AudioFormat,
          AudioFormat = value.AudioFormat, Speed = value.Speed, Pitch = value.Pitch, Volume = value.Volume },
        SpeechToTextClientConfig value => EmptyDefaults() with
        { Language = value.SpeechLanguage, SpeechLanguage = value.SpeechLanguage,
          TextLanguage = value.TextLanguage, SampleRate = value.SpeechSampleRate },
        RealtimeClientConfig value => EmptyDefaults() with
        { VoiceId = value.Voice, MediaType = value.OutputAudioFormat?.MediaType, SampleRate = value.OutputAudioFormat?.SampleRate,
          MaxOutputTokens = value.MaxOutputTokens, OutputModalities = value.OutputModalities ?? ImmutableArray<string>.Empty,
          TranscriptionModel = value.Transcription?.ModelName,
          TranscriptionLanguage = value.Transcription?.SpeechLanguage,
          TranscriptionPrompt = value.Transcription?.Prompt },
        ImageGenerationClientConfig value => EmptyDefaults() with
        { Count = value.Count, MediaType = value.MediaType, Width = value.ImageSize?.Width,
          Height = value.ImageSize?.Height, StreamingCount = value.StreamingCount },
        EmbeddingsClientConfig value => EmptyDefaults() with { Dimensions = value.Dimensions },
        HostedFilesClientConfig value => EmptyDefaults() with { Scope = value.Scope, Purpose = value.Purpose, Limit = value.Limit },
        _ => EmptyDefaults()
    };

    private static ProviderFamilyDefaultsSnapshot EmptyDefaults() => new()
    { OutputModalities = ImmutableArray<string>.Empty, StopSequences = ImmutableArray<string>.Empty };

    private string CompleteBackend(string providerKey, string? backendKey, ProviderClientFamily family)
    {
        _composition.Descriptors.TryGet(providerKey, out var descriptor);
        var candidates = descriptor!.Backends.Values
            .Where(backend => backend.Families.ContainsKey(family)).ToArray();
        var backend = string.IsNullOrWhiteSpace(backendKey)
            ? candidates.SingleOrDefault(static item => item.IsDefault)
                ?? throw Error("BackendSelectionRequired", $"clients.{family}.provider.backend",
                    $"Provider '{providerKey}' has no unique default backend for '{family}'.", providerKey)
            : candidates.SingleOrDefault(item => string.Equals(item.BackendKey, backendKey, StringComparison.Ordinal))
                ?? throw Error("BackendUnsupported", $"clients.{family}.provider.backend",
                    $"Provider '{providerKey}' does not support backend '{backendKey}' for '{family}'.", providerKey);
        return backend.BackendKey;
    }

    private ProviderAuthentication CompleteAuthentication(
        string providerKey,
        string backendKey,
        ProviderClientFamily family,
        ProviderAuthentication? authentication)
    {
        _composition.Descriptors.TryGet(providerKey, out var descriptor);
        var backend = descriptor!.Backends[backendKey];
        var supported = backend.Authentication.Where(item => item.SupportedFamilies.Contains(family)).ToArray();
        if (authentication is not null)
        {
            if (!supported.Any(item => item.Kind == GetKind(authentication)))
                throw Error("UnsupportedAuthentication", $"clients.{family}.provider.authentication",
                    $"Authentication '{GetKind(authentication)}' is not supported by '{providerKey}/{backendKey}' for '{family}'.", providerKey);
            return authentication;
        }

        // The host's default comes before the backend's declared one, when the backend supports its kind here.
        if (_defaults?.GetDefault(providerKey, backendKey) is { } hostDefault &&
            supported.Any(item => item.Kind == GetKind(hostDefault)))
            return hostDefault;

        var selected = supported.SingleOrDefault(static item => item.IsDefault)
            ?? throw Error("AuthenticationSelectionRequired", $"clients.{family}.provider.authentication",
                $"Provider/backend '{providerKey}/{backendKey}' has no unique default authentication for '{family}'.", providerKey);
        return selected.Kind switch
        {
            ProviderAuthenticationKind.ApiKey when !string.IsNullOrWhiteSpace(selected.DefaultSecretKey) =>
                new ApiKeyProviderAuthentication { SecretKey = selected.DefaultSecretKey },
            ProviderAuthenticationKind.Anonymous => new AnonymousProviderAuthentication(),
            _ => throw Error("AuthenticationConfigurationRequired", $"clients.{family}.provider.authentication",
                $"Authentication '{selected.Kind}' requires an explicit portable reference.", providerKey)
        };
    }

    private ProviderPayloadSnapshot SnapshotPayload(
        string providerKey,
        ProviderClientFamily family,
        ProviderPayloadKind kind,
        object? payload)
    {
        if (payload is null)
            return new ProviderPayloadSnapshot
            {
                ContractId = "none",
                CanonicalPayload = ImmutableArray<byte>.Empty,
                Fingerprint = ComputeHash(string.Empty)
            };
        if (!_composition.Serialization.TryGet(providerKey, family, kind, out var contract) || contract is null)
            throw Error("ProviderPayloadNotRegistered", $"clients.{family}.{kind}",
                $"Provider '{providerKey}' does not declare a '{kind}' payload contract.", providerKey);
        _composition.ValidatePayload(providerKey, family, kind, payload, $"clients.{family}.{kind}");
        var snapshot = contract.Snapshot(payload);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, contract.JsonTypeInfo);
        return new ProviderPayloadSnapshot
        {
            ContractId = contract.RuntimeType.FullName ?? contract.RuntimeType.Name,
            CanonicalPayload = ImmutableArray.Create(bytes),
            Fingerprint = Convert.ToHexString(SHA256.HashData(bytes))
        };
    }

    private object? RestorePayload(
        string providerKey,
        ProviderPayloadSnapshot snapshot,
        ProviderClientFamily family,
        ProviderPayloadKind kind)
    {
        if (snapshot.ContractId == "none")
            return null;
        if (!_composition.Serialization.TryGet(providerKey, family, kind, out var contract) ||
            contract is null)
            throw Error("ProviderPayloadContractMismatch", $"clients.{family}.{kind}",
                $"Provider '{providerKey}' has no payload contract for family '{family}' and kind '{kind}'.");
        if (!string.Equals(contract.RuntimeType.FullName, snapshot.ContractId, StringComparison.Ordinal))
            throw Error("ProviderPayloadContractMismatch", $"clients.{family}.{kind}",
                $"Provider payload contract '{snapshot.ContractId}' does not match the registered contract " +
                $"'{contract.RuntimeType.FullName}' for provider '{providerKey}' and family '{family}'.");
        var value = JsonSerializer.Deserialize(
            snapshot.CanonicalPayload.AsSpan(),
            contract.JsonTypeInfo)
            ?? throw Error("ProviderPayloadInvalid", $"clients.{family}.{kind}",
                $"Provider payload contract '{providerKey}' could not be restored.");
        var validation = contract.Validate(value);
        if (!validation.IsValid)
            throw Error(
                validation.Errors.Count == 1 ? validation.Errors[0].Code : "ProviderPayloadInvalid",
                $"clients.{family}.{kind}",
                string.Join("; ", validation.Errors.Select(static issue => issue.Message)));
        return value;
    }

    private bool IsCompatible(ProviderReference? selection, ProviderBackendIdentity selected) =>
        selection is null ||
        (string.Equals(_composition.Descriptors.Canonicalize(selection.Key), selected.ProviderKey, StringComparison.Ordinal) &&
         (string.IsNullOrWhiteSpace(selection.Backend) ||
          string.Equals(selection.Backend, selected.BackendKey, StringComparison.Ordinal)));

    private static ProviderAuthenticationKind GetKind(ProviderAuthentication authentication) => authentication switch
    {
        ApiKeyProviderAuthentication or ExplicitApiKeyProviderAuthentication => ProviderAuthenticationKind.ApiKey,
        OAuthProviderAuthentication => ProviderAuthenticationKind.OAuth,
        ExternalIdentityProviderAuthentication => ProviderAuthenticationKind.ExternalIdentity,
        AnonymousProviderAuthentication => ProviderAuthenticationKind.Anonymous,
        _ => throw new ArgumentOutOfRangeException(nameof(authentication))
    };

    private static string GetStableAuthenticationIdentity(ProviderAuthentication authentication) => authentication switch
    {
        ApiKeyProviderAuthentication value => $"api-key:{value.SecretKey}",
        ExplicitApiKeyProviderAuthentication value => $"explicit:{value.RuntimeRegistrationName}",
        OAuthProviderAuthentication value => $"oauth:{value.StoreKey ?? "default"}:{value.AuthorizationProfile ?? "default"}:{value.AccountId}",
        ExternalIdentityProviderAuthentication value => $"external:{value.CredentialName}",
        AnonymousProviderAuthentication => "anonymous",
        _ => throw new ArgumentOutOfRangeException(nameof(authentication))
    };

    private static void RejectCredentialHeaders(
        ImmutableDictionary<string, string> headers,
        string providerKey,
        ProviderClientFamily family)
    {
        foreach (var header in headers.Keys)
            if (header.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                header.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                header.Equals("api-key", StringComparison.OrdinalIgnoreCase) ||
                header.Equals("x-api-key", StringComparison.OrdinalIgnoreCase) ||
                header.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                throw Error("AuthenticationHeaderNotAllowed", $"clients.{family}.customHeaders.{header}",
                    $"Header '{header}' cannot carry provider credentials.", providerKey, family);
    }

    private static string ComputeHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static AgentRunConfigurationException Error(
        string code,
        string path,
        string message,
        string? providerKey = null,
        ProviderClientFamily? family = null) => new ClientSetupException(new ClientSetupDiagnostic
        {
            Code = code,
            Path = path,
            Message = message,
            ProviderKey = providerKey,
            Family = family
        });
}

// Keep the default serializer shape used by existing provider fingerprints, with generated metadata.
[System.Text.Json.Serialization.JsonSerializable(typeof(ProviderFamilyDefaultsSnapshot))]
internal partial class ProviderFingerprintJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
