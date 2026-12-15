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
        AgentClientsConfig? runClients = null,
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

        ProviderClientConfig? effective = null;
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
        effective ??= CreateFamilyConfig(family);

        var headers = effective.CustomHeaders is null
            ? ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
            : effective.CustomHeaders.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
        RejectCredentialHeaders(headers, canonicalProvider, family);
        var providerPayload = SnapshotPayload(
            canonicalProvider, family, ProviderPayloadKind.Configuration, effective.ProviderConfig);
        var operationPayload = SnapshotPayload(
            canonicalProvider, family, ProviderPayloadKind.OperationOptions, GetOperationPayload(effective));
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

        void ApplyCompatible(ProviderClientConfig? layer, ProviderConfigurationLayer source)
        {
            if (layer is null || !IsCompatible(layer.Provider, selectedIdentity))
                return;
            effective ??= CreateFamilyConfig(family);
            if (layer.Provider is not null)
            {
                effective.Provider = layer.Provider;
                provenance[nameof(ProviderClientConfig.Provider)] = source;
            }
            Set(layer.ModelName, value => effective.ModelName = value, nameof(ProviderClientConfig.ModelName));
            Set(layer.Endpoint, value => effective.Endpoint = value, nameof(ProviderClientConfig.Endpoint));
            if (layer.CustomHeaders is not null)
            {
                effective.CustomHeaders = new Dictionary<string, string>(layer.CustomHeaders, StringComparer.OrdinalIgnoreCase);
                provenance[nameof(ProviderClientConfig.CustomHeaders)] = source;
            }
            if (layer.ProviderConfig is not null)
            {
                effective.ProviderConfig = layer.ProviderConfig;
                provenance[nameof(ProviderClientConfig.ProviderConfig)] = source;
            }
            ApplyFamilyFields(layer, effective, provenance, source);

            void Set(string? value, Action<string> assign, string name)
            {
                if (value is null) return;
                assign(value);
                provenance[name] = source;
            }
        }
    }

    /// <summary>
    /// Refuses a run-supplied overlay that would send inherited credentials somewhere else: an overlay that names
    /// no provider keeps <paramref name="inherited"/>'s credentials, so it may not change their endpoint or
    /// provider configuration.
    /// </summary>
    internal void EnsureRunOverlayKeepsCredentialDestination(
        EffectiveProviderClientConfig inherited,
        ProviderClientConfig runOverlay)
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
        ProviderClientConfig runLayer,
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

    internal static ProviderClientConfig OverlayResolvedInheritance(
        ProviderClientConfig resolvedParent,
        ProviderClientConfig childOverlay)
    {
        ArgumentNullException.ThrowIfNull(resolvedParent);
        ArgumentNullException.ThrowIfNull(childOverlay);
        if (childOverlay.Provider is not null)
            return ProviderClientConfigSnapshot.Clone(childOverlay);
        // Credentials the framework inherited from a parent were bound to the parent's destination when they were
        // inherited; nothing layered over them afterwards may move them.
        if (resolvedParent.AuthenticationIsInherited &&
            resolvedParent.Provider?.Authentication is not null and not AnonymousProviderAuthentication)
        {
            if (childOverlay.Endpoint is not null && !SameEndpoint(childOverlay.Endpoint, resolvedParent.Endpoint))
                throw RunDestinationError(FamilyOf(resolvedParent), resolvedParent.Provider.Key, "endpoint");
            if (childOverlay.ProviderConfig is not null &&
                !ReferenceEquals(childOverlay.ProviderConfig, resolvedParent.ProviderConfig))
                throw RunDestinationError(FamilyOf(resolvedParent), resolvedParent.Provider.Key, "providerConfig");
        }

        var result = ProviderClientConfigSnapshot.Clone(resolvedParent);
        if (childOverlay.ModelName is not null) result.ModelName = childOverlay.ModelName;
        if (childOverlay.Endpoint is not null) result.Endpoint = childOverlay.Endpoint;
        if (childOverlay.CustomHeaders is not null)
            result.CustomHeaders = new Dictionary<string, string>(childOverlay.CustomHeaders, StringComparer.OrdinalIgnoreCase);
        if (childOverlay.ProviderConfig is not null) result.ProviderConfig = childOverlay.ProviderConfig;
        var provenance = ImmutableDictionary.CreateBuilder<string, ProviderConfigurationLayer>(StringComparer.Ordinal);
        ApplyFamilyFields(childOverlay, result, provenance, ProviderConfigurationLayer.Run);
        return result;
    }

    /// <summary>Restores one fully resolved provider selection to portable authoring form.</summary>
    internal ProviderClientConfig ToAuthoringConfig(EffectiveProviderClientConfig effective)
    {
        ArgumentNullException.ThrowIfNull(effective);
        var target = CreateFamilyConfig(effective.Family);
        target.Provider = new ProviderReference
        {
            Key = effective.Provider.Backend.ProviderKey,
            Backend = effective.Provider.Backend.BackendKey,
            Authentication = ProviderClientConfigSnapshot.CloneAuthentication(
                effective.Provider.Authentication.Configuration)
        };
        target.ModelName = effective.ModelName;
        target.Endpoint = effective.Endpoint?.AbsoluteUri;
        target.CustomHeaders = effective.CustomHeaders.Count == 0
            ? null
            : new Dictionary<string, string>(effective.CustomHeaders, StringComparer.OrdinalIgnoreCase);
        target.ProviderConfig = RestorePayload(
            effective.Provider.Backend.ProviderKey,
            effective.ProviderConfiguration,
            effective.Family,
            ProviderPayloadKind.Configuration) as IProviderConfig;
        ProviderClientConfigSnapshot.SetProviderOptions(target, RestorePayload(
            effective.Provider.Backend.ProviderKey,
            effective.FamilyOperation,
            effective.Family,
            ProviderPayloadKind.OperationOptions));

        var defaults = effective.FamilyDefaults;
        switch (target)
        {
            case ChatClientConfig chat:
                chat.Temperature = defaults.Temperature;
                chat.TopP = defaults.TopP;
                chat.TopK = defaults.TopK;
                chat.MaxOutputTokens = defaults.MaxOutputTokens;
                chat.FrequencyPenalty = defaults.FrequencyPenalty;
                chat.PresencePenalty = defaults.PresencePenalty;
                chat.Seed = defaults.Seed;
                chat.StopSequences = defaults.StopSequences.IsDefault ? null : defaults.StopSequences.ToArray();
                chat.Reasoning = defaults.ReasoningEffort is null && defaults.ReasoningOutput is null
                    ? null
                    : new ReasoningOptions
                    {
                        Effort = defaults.ReasoningEffort,
                        Output = defaults.ReasoningOutput
                    };
                break;
            case RealtimeClientConfig realtime:
                realtime.Voice = defaults.VoiceId;
                realtime.MaxOutputTokens = defaults.MaxOutputTokens;
                realtime.OutputModalities = defaults.OutputModalities.IsDefault
                    ? null
                    : defaults.OutputModalities.ToArray();
                realtime.OutputAudioFormat = defaults.MediaType is null && defaults.SampleRate is null
                    ? null
                    : new RealtimeAudioFormatRunConfig
                    {
                        MediaType = defaults.MediaType,
                        SampleRate = defaults.SampleRate
                    };
                realtime.Transcription = defaults.TranscriptionModel is null &&
                    defaults.TranscriptionLanguage is null &&
                    defaults.TranscriptionPrompt is null
                    ? null
                    : new RealtimeTranscriptionRunConfig
                    {
                        ModelName = defaults.TranscriptionModel,
                        SpeechLanguage = defaults.TranscriptionLanguage,
                        Prompt = defaults.TranscriptionPrompt
                    };
                break;
            case ImageGenerationClientConfig image:
                image.Count = defaults.Count;
                image.StreamingCount = defaults.StreamingCount;
                image.MediaType = defaults.MediaType;
                image.ImageSize = defaults.Width is null && defaults.Height is null
                    ? null
                    : new ImageSizeRunConfig
                    {
                        Width = defaults.Width ?? 0,
                        Height = defaults.Height ?? 0
                    };
                break;
            case EmbeddingsClientConfig embeddings:
                embeddings.Dimensions = defaults.Dimensions;
                break;
            case TextToSpeechClientConfig tts:
                tts.VoiceId = defaults.VoiceId;
                tts.Language = defaults.Language;
                tts.AudioFormat = defaults.AudioFormat;
                tts.Speed = defaults.Speed;
                tts.Pitch = defaults.Pitch;
                tts.Volume = defaults.Volume;
                break;
            case SpeechToTextClientConfig stt:
                stt.SpeechLanguage = defaults.SpeechLanguage;
                stt.SpeechSampleRate = defaults.SampleRate;
                stt.TextLanguage = defaults.TextLanguage;
                break;
            case HostedFilesClientConfig files:
                files.Scope = defaults.Scope;
                files.Purpose = defaults.Purpose;
                files.Limit = defaults.Limit;
                break;
        }
        return target;
    }

    private static void ApplyFamilyFields(
        ProviderClientConfig layer,
        ProviderClientConfig effective,
        ImmutableDictionary<string, ProviderConfigurationLayer>.Builder provenance,
        ProviderConfigurationLayer source)
    {
        void SetStruct<T>(T? value, Action<T> assign, string name) where T : struct
        { if (value.HasValue) { assign(value.Value); provenance[name] = source; } }
        void SetText(string? value, Action<string> assign, string name)
        { if (value is not null) { assign(value); provenance[name] = source; } }

        switch (layer, effective)
        {
            case (TextToSpeechClientConfig from, TextToSpeechClientConfig to):
                SetText(from.VoiceId, value => to.VoiceId = value, nameof(from.VoiceId));
                SetText(from.Language, value => to.Language = value, nameof(from.Language));
                SetText(from.AudioFormat, value => to.AudioFormat = value, nameof(from.AudioFormat));
                SetStruct(from.Speed, value => to.Speed = value, nameof(from.Speed));
                SetStruct(from.Pitch, value => to.Pitch = value, nameof(from.Pitch));
                SetStruct(from.Volume, value => to.Volume = value, nameof(from.Volume));
                if (from.ProviderOptions is not null) to.ProviderOptions = from.ProviderOptions;
                break;
            case (SpeechToTextClientConfig from, SpeechToTextClientConfig to):
                SetText(from.SpeechLanguage, value => to.SpeechLanguage = value, nameof(from.SpeechLanguage));
                SetStruct(from.SpeechSampleRate, value => to.SpeechSampleRate = value, nameof(from.SpeechSampleRate));
                SetText(from.TextLanguage, value => to.TextLanguage = value, nameof(from.TextLanguage));
                if (from.ProviderOptions is not null) to.ProviderOptions = from.ProviderOptions;
                break;
            case (RealtimeClientConfig from, RealtimeClientConfig to):
                SetText(from.Voice, value => to.Voice = value, nameof(from.Voice));
                SetStruct(from.MaxOutputTokens, value => to.MaxOutputTokens = value, nameof(from.MaxOutputTokens));
                if (from.OutputModalities is not null) to.OutputModalities = from.OutputModalities.ToArray();
                if (from.OutputAudioFormat is not null) to.OutputAudioFormat = new RealtimeAudioFormatRunConfig
                    { MediaType = from.OutputAudioFormat.MediaType, SampleRate = from.OutputAudioFormat.SampleRate };
                if (from.Transcription is not null) to.Transcription = new RealtimeTranscriptionRunConfig
                    { ModelName = from.Transcription.ModelName, SpeechLanguage = from.Transcription.SpeechLanguage, Prompt = from.Transcription.Prompt };
                if (from.ProviderOptions is not null) to.ProviderOptions = from.ProviderOptions;
                break;
            case (ImageGenerationClientConfig from, ImageGenerationClientConfig to):
                SetStruct(from.Count, value => to.Count = value, nameof(from.Count));
                SetText(from.MediaType, value => to.MediaType = value, nameof(from.MediaType));
                SetStruct(from.StreamingCount, value => to.StreamingCount = value, nameof(from.StreamingCount));
                if (from.ImageSize is not null) to.ImageSize = new ImageSizeRunConfig { Width = from.ImageSize.Width, Height = from.ImageSize.Height };
                if (from.ProviderOptions is not null) to.ProviderOptions = from.ProviderOptions;
                break;
            case (EmbeddingsClientConfig from, EmbeddingsClientConfig to):
                SetStruct(from.Dimensions, value => to.Dimensions = value, nameof(from.Dimensions));
                if (from.ProviderOptions is not null) to.ProviderOptions = from.ProviderOptions;
                break;
            case (HostedFilesClientConfig from, HostedFilesClientConfig to):
                SetText(from.Scope, value => to.Scope = value, nameof(from.Scope));
                SetText(from.Purpose, value => to.Purpose = value, nameof(from.Purpose));
                SetStruct(from.Limit, value => to.Limit = value, nameof(from.Limit));
                if (from.ProviderOptions is not null) to.ProviderOptions = from.ProviderOptions;
                break;
            case (DecisionClientConfig from, DecisionClientConfig to):
                if (from.ProviderOptions is not null) to.ProviderOptions = from.ProviderOptions;
                break;
            case (ChatClientConfig from, ChatClientConfig to):
                SetStruct(from.Temperature, value => to.Temperature = value, nameof(from.Temperature));
                SetStruct(from.TopP, value => to.TopP = value, nameof(from.TopP));
                SetStruct(from.TopK, value => to.TopK = value, nameof(from.TopK));
                SetStruct(from.MaxOutputTokens, value => to.MaxOutputTokens = value, nameof(from.MaxOutputTokens));
                SetStruct(from.FrequencyPenalty, value => to.FrequencyPenalty = value, nameof(from.FrequencyPenalty));
                SetStruct(from.PresencePenalty, value => to.PresencePenalty = value, nameof(from.PresencePenalty));
                SetStruct(from.Seed, value => to.Seed = value, nameof(from.Seed));
                if (from.StopSequences is not null)
                {
                    to.StopSequences = from.StopSequences.ToArray();
                    provenance[nameof(from.StopSequences)] = source;
                }
                if (from.Reasoning is not null)
                {
                    to.Reasoning = from.Reasoning.Clone();
                    provenance[nameof(from.Reasoning)] = source;
                }
                if (from.RuntimeResponseFormat is not null)
                {
                    to.RuntimeResponseFormat = from.RuntimeResponseFormat;
                    provenance[nameof(from.RuntimeResponseFormat)] = source;
                }
                if (from.ProviderOptions is not null) to.ProviderOptions = from.ProviderOptions;
                break;
        }
    }

    private static ProviderFamilyDefaultsSnapshot SnapshotFamilyDefaults(ProviderClientConfig config) => config switch
    {
        ChatClientConfig value => EmptyDefaults() with
        {
            Temperature = value.Temperature, TopP = value.TopP, TopK = value.TopK,
            MaxOutputTokens = value.MaxOutputTokens, FrequencyPenalty = value.FrequencyPenalty,
            PresencePenalty = value.PresencePenalty, Seed = value.Seed,
            StopSequences = (value.StopSequences ?? []).ToImmutableArray(),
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
          MaxOutputTokens = value.MaxOutputTokens, OutputModalities = (value.OutputModalities ?? []).ToImmutableArray(),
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

    private static object? GetOperationPayload(ProviderClientConfig config) => config switch
    {
        ChatClientConfig value => value.ProviderOptions,
        RealtimeClientConfig value => value.ProviderOptions,
        ImageGenerationClientConfig value => value.ProviderOptions,
        EmbeddingsClientConfig value => value.ProviderOptions,
        TextToSpeechClientConfig value => value.ProviderOptions,
        SpeechToTextClientConfig value => value.ProviderOptions,
        HostedFilesClientConfig value => value.ProviderOptions,
        DecisionClientConfig value => value.ProviderOptions,
        _ => null
    };

    private static ProviderClientFamily FamilyOf(ProviderClientConfig config) => config switch
    {
        ChatClientConfig => ProviderClientFamily.Chat,
        RealtimeClientConfig => ProviderClientFamily.Realtime,
        ImageGenerationClientConfig => ProviderClientFamily.ImageGeneration,
        EmbeddingsClientConfig => ProviderClientFamily.Embeddings,
        TextToSpeechClientConfig => ProviderClientFamily.TextToSpeech,
        SpeechToTextClientConfig => ProviderClientFamily.SpeechToText,
        HostedFilesClientConfig => ProviderClientFamily.HostedFiles,
        VoiceActivityClientConfig => ProviderClientFamily.VoiceActivityDetection,
        EndOfTurnClientConfig => ProviderClientFamily.EndOfTurnDetection,
        DecisionClientConfig => ProviderClientFamily.Decision,
        ModelCatalogClientConfig => ProviderClientFamily.ModelCatalog,
        _ => ProviderClientFamily.Chat
    };

    private static ProviderClientConfig CreateFamilyConfig(ProviderClientFamily family) => family switch
    {
        ProviderClientFamily.Chat => new ChatClientConfig(),
        ProviderClientFamily.Realtime => new RealtimeClientConfig(),
        ProviderClientFamily.ImageGeneration => new ImageGenerationClientConfig(),
        ProviderClientFamily.Embeddings => new EmbeddingsClientConfig(),
        ProviderClientFamily.TextToSpeech => new TextToSpeechClientConfig(),
        ProviderClientFamily.SpeechToText => new SpeechToTextClientConfig(),
        ProviderClientFamily.HostedFiles => new HostedFilesClientConfig(),
        ProviderClientFamily.VoiceActivityDetection => new VoiceActivityClientConfig(),
        ProviderClientFamily.EndOfTurnDetection => new EndOfTurnClientConfig(),
        ProviderClientFamily.Decision => new DecisionClientConfig(),
        ProviderClientFamily.ModelCatalog => new ModelCatalogClientConfig(),
        _ => new ProviderClientConfig()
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
