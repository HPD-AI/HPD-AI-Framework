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
        ClientsSettings? runClients = null,
        AgentProviderProfileIndex? profileIndex = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var agentFamily = agent.Clients.GetFamilyConfig(family);
        var runFamily = runClients?.GetFamilyConfig(family);
        var explicitDraft = runFamily?.Provider ?? agentFamily?.Provider;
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

        IProviderClientSettings? effective = null;
        ApplyCompatible(profile?.Clients.GetFamilyConfig(family), ProviderConfigurationLayer.Profile);
        ApplyCompatible(agentFamily, ProviderConfigurationLayer.Agent);
        // A run that names no authentication of its own uses credentials configured elsewhere (the agent's, a
        // profile's, or a default). It cannot send them anywhere but where they would otherwise go. A run layer
        // whose authentication the framework inherited from a parent was checked where it was inherited.
        if (runFamily is not null && runFamily.Provider?.Authentication is null)
            EnsureCredentialDestinationUnchanged(
                runFamily, effective?.Endpoint, effective?.ProviderConfig,
                canonicalProvider, family, authentication);
        ApplyCompatible(runFamily, ProviderConfigurationLayer.Run);
        effective ??= ProviderClientSettings.Create(family);

        var headers = effective.CustomHeaders is null
            ? ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
            : effective.CustomHeaders.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
        RejectCredentialHeaders(headers, canonicalProvider, family);
        var providerPayload = SnapshotPayload(
            canonicalProvider, family, ProviderPayloadKind.Configuration, effective.ProviderConfig);
        var operationPayload = SnapshotPayload(
            canonicalProvider, family, ProviderPayloadKind.OperationOptions, ProviderClientSettings.ProviderOptions(effective));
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

        void ApplyCompatible(IProviderClientSettings? layer, ProviderConfigurationLayer source)
        {
            if (layer is null || !IsCompatible(layer.Provider, selectedIdentity))
                return;
            // Member by member: each member the layer sets replaces the one beneath. The family's own layering rule (a layer that names a
            // provider starts the family fresh) does not apply here, because the layer is compatible with the provider already selected.
            effective = effective is null ? layer : ProviderClientSettings.Overlay(effective, layer);
            foreach (var name in ProviderClientSettings.SetMembers(layer))
                if (!ProviderClientSettings.IsRuntimeOnlyMember(name))
                    provenance[name] = source;
        }
    }

    /// <summary>
    /// Refuses a run-supplied overlay that would send inherited credentials somewhere else: an overlay that names
    /// no provider keeps <paramref name="inherited"/>'s credentials, so it may not change their endpoint or
    /// provider configuration.
    /// </summary>
    internal void EnsureRunOverlayKeepsCredentialDestination(
        EffectiveProviderClientConfig inherited,
        IProviderClientSettings runOverlay)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(runOverlay);
        if (runOverlay.Provider is not null)
            return;
        var providerKey = inherited.Provider.Backend.ProviderKey;
        if (inherited.Provider.Authentication.Configuration is AnonymousProviderAuthentication)
            return;
        if (runOverlay.Endpoint is not null && !SameEndpoint(runOverlay.Endpoint, inherited.Endpoint?.AbsoluteUri))
            throw RunDestinationError(inherited.Family, providerKey, "endpoint");
        if (runOverlay.ProviderConfig is not null &&
            SnapshotPayload(providerKey, inherited.Family, ProviderPayloadKind.Configuration, runOverlay.ProviderConfig)
                .Fingerprint != inherited.ProviderConfiguration.Fingerprint)
            throw RunDestinationError(inherited.Family, providerKey, "providerConfig");
    }

    private void EnsureCredentialDestinationUnchanged(
        IProviderClientSettings runLayer,
        string? currentEndpoint,
        IProviderConfig? currentProviderConfig,
        string providerKey,
        ProviderClientFamily family,
        ProviderAuthentication authentication)
    {
        // Anonymous access carries no secret, so there is nothing to keep bound.
        if (authentication is AnonymousProviderAuthentication)
            return;
        if (runLayer.Endpoint is not null && !SameEndpoint(runLayer.Endpoint, currentEndpoint))
            throw RunDestinationError(family, providerKey, "endpoint");
        if (runLayer.ProviderConfig is not null && !ReferenceEquals(runLayer.ProviderConfig, currentProviderConfig))
        {
            var current = currentProviderConfig is null
                ? null
                : SnapshotPayload(providerKey, family, ProviderPayloadKind.Configuration, currentProviderConfig).Fingerprint;
            var requested = SnapshotPayload(providerKey, family, ProviderPayloadKind.Configuration, runLayer.ProviderConfig).Fingerprint;
            if (!string.Equals(current, requested, StringComparison.Ordinal))
                throw RunDestinationError(family, providerKey, "providerConfig");
        }
    }

    internal static bool SameEndpoint(string requested, string? current)
    {
        if (current is null)
            return false;
        return Uri.TryCreate(requested, UriKind.Absolute, out var left) &&
            Uri.TryCreate(current, UriKind.Absolute, out var right)
            ? string.Equals(left.AbsoluteUri, right.AbsoluteUri, StringComparison.Ordinal)
            : string.Equals(requested, current, StringComparison.Ordinal);
    }

    internal static AgentRunConfigurationException RunDestinationError(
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
    /// Layers a child's overlay over a resolved parent: an overlay that names a provider starts the family fresh; otherwise each member the
    /// overlay sets replaces the parent's, and credentials the framework inherited from the parent cannot be moved.
    /// </summary>
    internal static IProviderClientSettings OverlayResolvedInheritance(
        IProviderClientSettings resolvedParent,
        IProviderClientSettings childOverlay)
    {
        ArgumentNullException.ThrowIfNull(resolvedParent);
        ArgumentNullException.ThrowIfNull(childOverlay);
        return ProviderClientConfigSnapshot.Clone(ProviderClientSettings.Layer(resolvedParent, childOverlay));
    }

    /// <summary>Restores one fully resolved provider selection to portable authoring form.</summary>
    internal IProviderClientSettings ToAuthoringConfig(EffectiveProviderClientConfig effective)
    {
        ArgumentNullException.ThrowIfNull(effective);
        IProviderClientSettings target = ProviderClientSettings.Create(effective.Family);
        target = ProviderClientSettings.WithProvider(target, new ProviderReference
        {
            Key = effective.Provider.Backend.ProviderKey,
            Backend = effective.Provider.Backend.BackendKey,
            Authentication = ProviderClientConfigSnapshot.CloneAuthentication(
                effective.Provider.Authentication.Configuration)
        });
        if (effective.ModelName is not null)
            target = ProviderClientSettings.WithModelName(target, effective.ModelName);
        if (effective.Endpoint is not null)
            target = ProviderClientSettings.WithEndpoint(target, effective.Endpoint.AbsoluteUri);
        if (effective.CustomHeaders.Count > 0)
            target = ProviderClientSettings.WithCustomHeaders(
                target, effective.CustomHeaders.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase));
        if (RestorePayload(
            effective.Provider.Backend.ProviderKey,
            effective.ProviderConfiguration,
            effective.Family,
            ProviderPayloadKind.Configuration) is IProviderConfig providerConfig)
            target = ProviderClientSettings.WithProviderConfig(target, providerConfig);
        if (RestorePayload(
            effective.Provider.Backend.ProviderKey,
            effective.FamilyOperation,
            effective.Family,
            ProviderPayloadKind.OperationOptions) is { } options)
            target = ProviderClientSettings.WithProviderOptions(target, options);

        // Only a default the resolution carries is set, so a member that was never given stays unset.
        var defaults = effective.FamilyDefaults;
        switch (target)
        {
            case ChatClientSettings chat:
                if (defaults.Temperature is { } temperature) chat = chat with { Temperature = temperature };
                if (defaults.TopP is { } topP) chat = chat with { TopP = topP };
                if (defaults.TopK is { } topK) chat = chat with { TopK = topK };
                if (defaults.MaxOutputTokens is { } maxOutputTokens) chat = chat with { MaxOutputTokens = maxOutputTokens };
                if (defaults.FrequencyPenalty is { } frequencyPenalty) chat = chat with { FrequencyPenalty = frequencyPenalty };
                if (defaults.PresencePenalty is { } presencePenalty) chat = chat with { PresencePenalty = presencePenalty };
                if (defaults.Seed is { } seed) chat = chat with { Seed = seed };
                if (!defaults.StopSequences.IsDefaultOrEmpty) chat = chat with { StopSequences = defaults.StopSequences };
                if (defaults.ReasoningEffort is not null || defaults.ReasoningOutput is not null)
                    chat = chat with { Reasoning = new ReasoningOptions { Effort = defaults.ReasoningEffort, Output = defaults.ReasoningOutput } };
                return chat;
            case RealtimeClientSettings realtime:
                if (defaults.VoiceId is not null) realtime = realtime with { Voice = defaults.VoiceId };
                if (defaults.MaxOutputTokens is { } realtimeMaxTokens) realtime = realtime with { MaxOutputTokens = realtimeMaxTokens };
                if (!defaults.OutputModalities.IsDefaultOrEmpty) realtime = realtime with { OutputModalities = defaults.OutputModalities };
                if (defaults.MediaType is not null || defaults.SampleRate is not null)
                    realtime = realtime with { OutputAudioFormat = new RealtimeAudioFormatSettings { MediaType = defaults.MediaType, SampleRate = defaults.SampleRate } };
                if (defaults.TranscriptionModel is not null || defaults.TranscriptionLanguage is not null || defaults.TranscriptionPrompt is not null)
                    realtime = realtime with
                    {
                        Transcription = new RealtimeTranscriptionSettings
                        {
                            ModelName = defaults.TranscriptionModel,
                            SpeechLanguage = defaults.TranscriptionLanguage,
                            Prompt = defaults.TranscriptionPrompt
                        }
                    };
                return realtime;
            case ImageGenerationClientSettings image:
                if (defaults.Count is { } count) image = image with { Count = count };
                if (defaults.StreamingCount is { } streamingCount) image = image with { StreamingCount = streamingCount };
                if (defaults.MediaType is not null) image = image with { MediaType = defaults.MediaType };
                if (defaults.Width is not null || defaults.Height is not null)
                    image = image with { ImageSize = new ImageSizeSettings { Width = defaults.Width ?? 0, Height = defaults.Height ?? 0 } };
                return image;
            case EmbeddingsClientSettings embeddings:
                return defaults.Dimensions is { } dimensions ? embeddings with { Dimensions = dimensions } : embeddings;
            case TextToSpeechClientSettings tts:
                if (defaults.VoiceId is not null) tts = tts with { VoiceId = defaults.VoiceId };
                if (defaults.Language is not null) tts = tts with { Language = defaults.Language };
                if (defaults.AudioFormat is not null) tts = tts with { AudioFormat = defaults.AudioFormat };
                if (defaults.Speed is { } speed) tts = tts with { Speed = speed };
                if (defaults.Pitch is { } pitch) tts = tts with { Pitch = pitch };
                if (defaults.Volume is { } volume) tts = tts with { Volume = volume };
                return tts;
            case SpeechToTextClientSettings stt:
                if (defaults.SpeechLanguage is not null) stt = stt with { SpeechLanguage = defaults.SpeechLanguage };
                if (defaults.SampleRate is { } sampleRate) stt = stt with { SpeechSampleRate = sampleRate };
                if (defaults.TextLanguage is not null) stt = stt with { TextLanguage = defaults.TextLanguage };
                return stt;
            case HostedFilesClientSettings files:
                if (defaults.Scope is not null) files = files with { Scope = defaults.Scope };
                if (defaults.Purpose is not null) files = files with { Purpose = defaults.Purpose };
                if (defaults.Limit is { } limit) files = files with { Limit = limit };
                return files;
            default:
                return target;
        }
    }

    private static ProviderFamilyDefaultsSnapshot SnapshotFamilyDefaults(IProviderClientSettings config) => config switch
    {
        ChatClientSettings value => EmptyDefaults() with
        {
            Temperature = value.Temperature, TopP = value.TopP, TopK = value.TopK,
            MaxOutputTokens = value.MaxOutputTokens, FrequencyPenalty = value.FrequencyPenalty,
            PresencePenalty = value.PresencePenalty, Seed = value.Seed,
            StopSequences = value.StopSequences.IsDefault ? ImmutableArray<string>.Empty : value.StopSequences,
            ReasoningEffort = value.Reasoning?.Effort, ReasoningOutput = value.Reasoning?.Output
        },
        TextToSpeechClientSettings value => EmptyDefaults() with
        { VoiceId = value.VoiceId, Language = value.Language, MediaType = value.AudioFormat,
          AudioFormat = value.AudioFormat, Speed = value.Speed, Pitch = value.Pitch, Volume = value.Volume },
        SpeechToTextClientSettings value => EmptyDefaults() with
        { Language = value.SpeechLanguage, SpeechLanguage = value.SpeechLanguage,
          TextLanguage = value.TextLanguage, SampleRate = value.SpeechSampleRate },
        RealtimeClientSettings value => EmptyDefaults() with
        { VoiceId = value.Voice, MediaType = value.OutputAudioFormat?.MediaType, SampleRate = value.OutputAudioFormat?.SampleRate,
          MaxOutputTokens = value.MaxOutputTokens, OutputModalities = value.OutputModalities.IsDefault ? ImmutableArray<string>.Empty : value.OutputModalities,
          TranscriptionModel = value.Transcription?.ModelName,
          TranscriptionLanguage = value.Transcription?.SpeechLanguage,
          TranscriptionPrompt = value.Transcription?.Prompt },
        ImageGenerationClientSettings value => EmptyDefaults() with
        { Count = value.Count, MediaType = value.MediaType, Width = value.ImageSize?.Width,
          Height = value.ImageSize?.Height, StreamingCount = value.StreamingCount },
        EmbeddingsClientSettings value => EmptyDefaults() with { Dimensions = value.Dimensions },
        HostedFilesClientSettings value => EmptyDefaults() with { Scope = value.Scope, Purpose = value.Purpose, Limit = value.Limit },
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
