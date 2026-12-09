using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using HPD.Agent;
using HPD.Agent.Audio.ProviderContracts.VoiceActivity;
using HPD.Agent.Audio.VoiceActivity;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using HPD.Agent.Providers.Audio.Silero;

var limits = new VoiceActivityOperationalLimits(
    maximumSources: 2,
    maximumObservationHistory: 32,
    maximumCorrectionHistory: 4,
    maximumWindow: TimeSpan.FromSeconds(1),
    maximumProcessingLatency: TimeSpan.FromMilliseconds(250));
var request = new VoiceActivityRequest(
    VoiceActivityProfile.Fused,
    ActivityResponsiveness.Balanced,
    VoiceActivityNoiseEnvironment.Variable,
    VoiceActivitySpeechContinuity.Natural,
    TimeSpan.FromMilliseconds(200),
    [
        new ActivitySourceRequest("local", ActivitySourceKind.LocalDetector,
            ActivitySourceRole.Authoritative, required: true),
        new ActivitySourceRequest("provider", ActivitySourceKind.ProviderNative,
            ActivitySourceRole.Corroborating, required: false),
    ],
    ActivityDegradationPolicy.AllowOptionalSources,
    limits);

var encoded = JsonSerializer.SerializeToUtf8Bytes(request, VoiceActivityJsonContext.Default.VoiceActivityRequest);
var decoded = JsonSerializer.Deserialize(encoded, VoiceActivityJsonContext.Default.VoiceActivityRequest)
    ?? throw new InvalidOperationException("The request did not roundtrip.");

if (decoded.Profile != request.Profile || decoded.Sources.Count != 2 || decoded.Sources[0].SourceKey != "local")
    throw new InvalidOperationException("The generated metadata changed immutable voice-activity intent.");
if (encoded.Length == 0)
    throw new InvalidOperationException("The generated payload is empty.");

var provider = new SmokeProvider();
var product = await CreateProductAsync<SmokeProvider, VoiceActivitySourceProduct>(provider,
    new ProviderClientConfig { Provider = new ProviderReference { Key = provider.ProviderKey }, ModelName = "native-vad" },
    new ProviderComponentLifetimeContext(AudioSessionId: "native-audio",
        Lifetime: ProviderFamilyLifetime.StatefulPerAudioSession));
if (product is not VoiceActivitySourceProduct.BorrowedSynchronous)
    throw new InvalidOperationException("The typed provider product did not survive native binding.");

var sileroModel = System.Environment.GetEnvironmentVariable("HPD_SILERO_VAD_MODEL_PATH");
if (!string.IsNullOrWhiteSpace(sileroModel))
{
    var silero = new SileroAudioProvider();
    var detector = await CreateProductAsync<SileroAudioProvider, HPD.Audio.VoiceActivity.IVoiceActivityDetector>(silero,
        new ProviderClientConfig
        {
            Provider = new ProviderReference { Key = SileroAudioProvider.Key },
            ModelName = SileroAudioProvider.DefaultModel,
            ProviderConfig = new SileroVadOptions { ModelPath = sileroModel }
        },
        new ProviderComponentLifetimeContext(AudioSessionId: "native-silero",
            Lifetime: ProviderFamilyLifetime.StatefulPerAudioSession),
        disposeOwner: false);
    var frame = new float[detector.FrameSize];
    var soakText = System.Environment.GetEnvironmentVariable("HPD_SILERO_SOAK_WINDOWS");
    var soakWindows = string.IsNullOrWhiteSpace(soakText) ? 1 : int.Parse(soakText, System.Globalization.CultureInfo.InvariantCulture);
    if (soakWindows is < 1 or > 1_000_000)
        throw new InvalidOperationException("HPD_SILERO_SOAK_WINDOWS must be between 1 and 1000000.");
    var soakStarted = System.Diagnostics.Stopwatch.GetTimestamp();
    for (var index = 1; index <= soakWindows; index++)
    {
        var probability = detector.Detect(frame);
        if (probability is < 0 or > 1)
            throw new InvalidOperationException("The real Silero ONNX detector did not execute under NativeAOT.");
    }
    var soakElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(soakStarted);
    if (soakWindows > 1)
        Console.WriteLine($"silero-soak-windows={soakWindows} elapsed-ms={soakElapsed.TotalMilliseconds:F0} " +
            $"windows-per-second={soakWindows / soakElapsed.TotalSeconds:F0}");
    detector.Dispose();
}

Console.WriteLine("voice-activity-aot=pass");

// Binds one voice-activity provider the way ProviderFamilyClientRuntime does, without the
// provider-composition and credential plumbing this NativeAOT smoke does not exercise.
static async Task<TProduct> CreateProductAsync<TProvider, TProduct>(
    TProvider provider,
    ProviderClientConfig configuration,
    ProviderComponentLifetimeContext lifetime,
    bool disposeOwner = true)
    where TProvider : IProviderClientFactory<TProduct>
    where TProduct : class
{
    var emptyPayload = new ProviderPayloadSnapshot
    {
        ContractId = "hpd.provider.smoke.empty.v1",
        CanonicalPayload = ImmutableArray<byte>.Empty,
        Fingerprint = "empty"
    };
    var effectiveConfig = new EffectiveProviderClientConfig
    {
        Provider = new ResolvedProviderSelection
        {
            Backend = new ProviderBackendIdentity(configuration.Provider?.Key ?? "aot-smoke", "local"),
            Authentication = new EffectiveProviderAuthentication
            {
                Configuration = new AnonymousProviderAuthentication(),
                Kind = ProviderAuthenticationKind.Anonymous,
                StableReferenceIdentity = "anonymous",
                Scopes = ImmutableArray<string>.Empty
            }
        },
        Family = ProviderClientFamily.VoiceActivityDetection,
        ModelName = configuration.ModelName,
        Endpoint = null,
        CustomHeaders = ImmutableDictionary<string, string>.Empty,
        ProviderConfiguration = configuration.ProviderConfig is SileroVadOptions sileroOptions
            ? new ProviderPayloadSnapshot
            {
                ContractId = "hpd.provider.silero.vadoptions.v1",
                CanonicalPayload = ImmutableArray.Create(
                    JsonSerializer.SerializeToUtf8Bytes(sileroOptions, SileroJsonContext.Default.SileroVadOptions)),
                Fingerprint = "silero-vad-options"
            }
            : emptyPayload,
        FamilyOperation = emptyPayload,
        FamilyDefaults = new ProviderFamilyDefaultsSnapshot { StopSequences = [], OutputModalities = [] },
        Provenance = new ProviderConfigurationProvenance
        {
            Fields = ImmutableDictionary<string, ProviderConfigurationLayer>.Empty
        },
        ProviderManifestRevision = "aot-smoke",
        ConstructionFingerprint = "aot-smoke"
    };

    var authorizationScope = new ProviderAuthorizationScopeSnapshot { TrustDomainId = "aot-smoke" };
    var grant = new ProviderAuthorizationGrantSnapshot
    {
        GrantIdentity = "anonymous",
        RequestedScopes = [],
        RequestedScopeSetIdentity = "none"
    };
    var plan = new ProviderCredentialPlan
    {
        Backend = effectiveConfig.Provider.Backend,
        Family = effectiveConfig.Family,
        AuthorizationScope = authorizationScope,
        Identity = new ProviderCredentialIdentity
        {
            ProviderKey = effectiveConfig.Provider.Backend.ProviderKey,
            BackendKey = effectiveConfig.Provider.Backend.BackendKey,
            Subject = "aot-smoke",
            TrustDomainId = "aot-smoke"
        },
        Grant = grant,
        StableCredentialIdentity = "anonymous",
        AuthorizationScopeIdentity = "aot-smoke"
    };

    var binding = provider.ResolveCredentialBinding(new ProviderClientBindingDescriptor
    {
        EffectiveConfig = effectiveConfig
    });
    ProviderCredentialBindingContext credentialBinding = binding == ProviderClientCredentialBinding.RequestTime
        ? new ProviderCredentialBindingContext.RequestTime(new UnusedCredentialSource(), plan)
        : new ProviderCredentialBindingContext.ConstructionTime(plan, new SmokeCredentialLease());

    var construction = await provider.CreateAsync(new ProviderClientConstructionContext
    {
        EffectiveConfig = effectiveConfig,
        AuthorizationScope = authorizationScope,
        Grant = grant,
        CredentialBinding = credentialBinding,
        Lifetime = lifetime,
        Services = new SmokeRuntimeServices()
    });

    // The smoke provider hands back an empty owner; Silero's owner is its detector, which the caller disposes.
    if (disposeOwner)
        await construction.Owner.DisposeAsync();
    return construction.Client;
}

sealed class SmokeProvider : IVoiceActivitySourceProvider
{
    public string ProviderKey => "native-smoke";
    public string DisplayName => "Native smoke";
    public ProviderMetadata GetMetadata() => new()
    {
        ProviderKey = ProviderKey,
        DisplayName = DisplayName,
        Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
        {
            [ProviderClientFamily.VoiceActivityDetection] = new()
            {
                Family = ProviderClientFamily.VoiceActivityDetection,
                Lifetime = ProviderFamilyLifetime.StatefulPerAudioSession,
            },
        },
    };
    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
        ProviderValidationResult.Success();

    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
        ProviderClientCredentialBinding.RequestTime;

    public ValueTask<ProviderClientConstruction<VoiceActivitySourceProduct>> CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Lifetime.Lifetime != ProviderFamilyLifetime.StatefulPerAudioSession)
            throw new ArgumentException("The smoke source requires one isolated source per audio session.", nameof(context));

        return ValueTask.FromResult(new ProviderClientConstruction<VoiceActivitySourceProduct>
        {
            Client = new VoiceActivitySourceProduct.BorrowedSynchronous(new SmokeSource()),
            Owner = ProviderClientConstructionUtilities.Own()
        });
    }

    public IProviderErrorHandler CreateErrorHandler() => throw new NotSupportedException();
}

sealed class SmokeSource : IBorrowedSynchronousVoiceActivitySource
{
    public VoiceActivitySourceCapabilities Capabilities { get; } = new(
        VoiceActivityInputOwnership.BorrowedSynchronous,
        [new VoiceActivityInputFormat(VoiceActivitySampleEncoding.SignedPcm16, 16_000, 1)],
        new VoiceActivityWindowCapability(TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(10), 1),
        new VoiceActivityMeasurementDescriptor(VoiceActivityMeasurementKind.BinaryDecision,
            new HPD.Agent.Authority.BoundedAscii("decision"), 0, 1, null),
        VoiceActivitySourceStateModel.Stateless, VoiceActivitySourceConcurrency.Serial,
        VoiceActivitySourceControl.Unsupported, VoiceActivitySourceControl.Unsupported,
        VoiceActivitySourceControl.Unsupported, VoiceActivitySourceControl.ReplacementRequired,
        true, false, 1);

    public VoiceActivitySourceOutcome Observe(scoped in VoiceActivityBorrowedWindow window) =>
        new VoiceActivitySourceOutcome.NoObservation(VoiceActivityNoObservationReason.Gap);
}

// The smoke binds anonymous, locally-owned providers, so credential preparation and acquisition
// are never reached. These exist only to satisfy the uniform construction contract.
sealed class UnusedCredentialSource : IProviderCredentialSource
{
    public ValueTask<ProviderCredentialPlan> PrepareAsync(
        ProviderCredentialRequest request,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The voice-activity AOT smoke does not prepare provider credentials.");

    public ValueTask<IProviderCredentialLease> AcquireAsync(
        ProviderCredentialPlan plan,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The voice-activity AOT smoke does not acquire provider credentials.");
}

sealed class SmokeCredentialLease : IProviderCredentialLease
{
    public ProviderCredential Credential { get; } = new ProviderCredential.Anonymous();

    public ProviderCredentialIdentity Identity { get; } = new()
    {
        ProviderKey = "aot-smoke",
        BackendKey = "local",
        Subject = "aot-smoke",
        TrustDomainId = "aot-smoke"
    };

    public ProviderCredentialGeneration Generation => new("aot-smoke");
    public DateTimeOffset? ExpiresAt => null;
    public CancellationToken RotationToken => CancellationToken.None;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class SmokeRuntimeServices : IProviderRuntimeServices
{
    public ILoggerFactory LoggerFactory { get; } = NullLoggerFactory.Instance;
    public IHttpClientFactory HttpClientFactory { get; } = new SmokeHttpClientFactory();
    public TimeProvider TimeProvider { get; } = TimeProvider.System;
    public IProviderTelemetry Telemetry { get; } = new SmokeTelemetry();
}

sealed class SmokeHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}

sealed class SmokeTelemetry : IProviderTelemetry
{
}
