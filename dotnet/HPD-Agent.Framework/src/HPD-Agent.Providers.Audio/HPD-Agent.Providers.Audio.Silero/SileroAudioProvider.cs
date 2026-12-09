// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using HPD.Audio.VoiceActivity;
using HPD.Audio.VoiceActivity.Silero;
using System.Text.Json;

namespace HPD.Agent.Providers.Audio.Silero;

/// <summary>
/// The agent's voice activity provider for Silero VAD (<see cref="AgentClientsConfig.VoiceActivity"/>): each client set
/// gets its own <see cref="IVoiceActivityDetector"/> at 16 kHz, over the process's shared model for the configured
/// <see cref="SileroVadOptions"/> (<see cref="SileroVoiceActivityModel.Shared"/>).
/// </summary>
/// <remarks>
/// A detector carries the model's recurrent state from frame to frame, so the family's lifetime is one audio session: a
/// call's client set builds its own and releases it at hang-up. The model loads once per process for each model file,
/// digest and thread count, the same one a call uses when the agent configures no voice activity provider.
/// </remarks>
[HpdProvider(Key, "Silero VAD")]
[HpdProviderBackend("local", ProviderAuthenticationKind.Anonymous, IsDefaultBackend = true, IsDefaultAuthentication = true)]
[HpdProviderFamily(ProviderClientFamily.VoiceActivityDetection,
    Lifetime = ProviderFamilyLifetime.StatefulPerAudioSession)]
[HpdProviderPayload(ProviderClientFamily.VoiceActivityDetection, ProviderPayloadKind.Configuration,
    typeof(SileroVadOptions), typeof(SileroJsonContext))]
public sealed class SileroAudioProvider : IProvider, IProviderClientFactory<IVoiceActivityDetector>
{
    /// <summary>The provider key, <c>silero</c>.</summary>
    public const string Key = "silero";

    /// <summary>The model name the provider reports.</summary>
    public const string DefaultModel = "silero-vad-" + SileroModelArtifact.Version;

    /// <summary>The sample rate of the frames the provider's detectors read: 16 kHz, the rate calls detect at.</summary>
    public const int SampleRate = 16_000;

    /// <inheritdoc />
    public string ProviderKey => Key;

    /// <inheritdoc />
    public string DisplayName => "Silero VAD";

    /// <inheritdoc />
    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return ProviderClientCredentialBinding.ConstructionTime;
    }

    /// <inheritdoc />
    public ValueTask<ProviderClientConstruction<IVoiceActivityDetector>> CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.EffectiveConfig.Family != ProviderClientFamily.VoiceActivityDetection)
            throw new ArgumentException("The effective provider family is not voice activity detection.", nameof(context));
        if (context.Lifetime.Lifetime != ProviderFamilyLifetime.StatefulPerAudioSession)
            throw new ArgumentException("Silero needs a detector of its own per audio session.", nameof(context));
        var validation = ValidateConfiguration(context.EffectiveConfig);
        if (!validation.IsValid)
            throw new ArgumentException(string.Join(" ", validation.Errors.Select(static issue => issue.Message)), nameof(context));

        var detector = CreateDetector(ReadOptions(context.EffectiveConfig));
        return ValueTask.FromResult(new ProviderClientConstruction<IVoiceActivityDetector>
        {
            Client = detector,
            Owner = ProviderClientConstructionUtilities.Own(detector)
        });
    }

    /// <summary>
    /// A detector of its own, at <see cref="SampleRate"/>, over the process's shared model for <paramref name="options"/>.
    /// </summary>
    /// <param name="options">The settings, or null for the defaults (the model shipped with HPD-Audio.VoiceActivity.Silero).</param>
    /// <exception cref="FileNotFoundException">There is no model file at the path; the message says where to get it.</exception>
    /// <exception cref="InvalidDataException">The file's digest differs, or it is not the streaming Silero model.</exception>
    public static SileroVoiceActivityDetector CreateDetector(SileroVadOptions? options = null) =>
        SileroVoiceActivityModel.Shared(ToModelOptions(options ?? new SileroVadOptions())).CreateDetector(SampleRate);

    /// <inheritdoc />
    public ProviderMetadata GetMetadata() => new()
    {
        ProviderKey = Key,
        DisplayName = DisplayName,
        DocumentationUri = new Uri("https://github.com/snakers4/silero-vad"),
        Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
        {
            [ProviderClientFamily.VoiceActivityDetection] = new()
            {
                Family = ProviderClientFamily.VoiceActivityDetection,
                Lifetime = ProviderFamilyLifetime.StatefulPerAudioSession,
                DefaultModelId = DefaultModel,
                SupportedModels = [DefaultModel],
                Capabilities = new Dictionary<string, object?>
                {
                    ["InputSampleRate"] = SampleRate,
                    ["InputChannels"] = 1,
                    ["FrameMilliseconds"] = 32,
                    ["ImplicitModelDownload"] = false,
                    ["ModelShipped"] = true,
                }
            }
        }
    };

    /// <inheritdoc />
    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var errors = new List<ProviderValidationIssue>();
        if (config.Family != ProviderClientFamily.VoiceActivityDetection)
            errors.Add(new ProviderValidationIssue("provider.family_unsupported", "family", $"Silero does not support provider family '{config.Family}'."));
        SileroVadOptions? options = null;
        try
        {
            options = ReadOptions(config);
        }
        catch (JsonException)
        {
            errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig", "The Silero provider configuration is not valid SileroVadOptions."));
        }
        if (options is not null)
        {
            if (options.ModelPath is { } path && (string.IsNullOrWhiteSpace(path) || !File.Exists(path)))
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig.modelPath", $"There is no Silero model at '{path}'."));
            if (!IsSha256(options.ModelSha256))
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig.modelSha256", "ModelSha256 must be exactly 64 lowercase hexadecimal characters."));
            if (options.IntraOpThreads is < 1 or > 64)
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig.intraOpThreads", "IntraOpThreads must be between 1 and 64."));
        }
        return errors.Count == 0 ? ProviderValidationResult.Success() : ProviderValidationResult.Failure(errors.ToArray());
    }

    /// <inheritdoc />
    public IProviderErrorHandler CreateErrorHandler() => SileroErrorHandler.Instance;

    // No configuration means the defaults: the shipped model.
    private static SileroVadOptions ReadOptions(EffectiveProviderClientConfig configuration) =>
        configuration.ProviderConfiguration.CanonicalPayload.IsDefaultOrEmpty
            ? new SileroVadOptions()
            : JsonSerializer.Deserialize(
                configuration.ProviderConfiguration.CanonicalPayload.AsSpan(),
                SileroJsonContext.Default.SileroVadOptions) ?? new SileroVadOptions();

    private static SileroVoiceActivityOptions ToModelOptions(SileroVadOptions options) => new()
    {
        ModelPath = options.ModelPath,
        ModelSha256 = options.ModelSha256,
        IntraOpThreads = options.IntraOpThreads
    };

    private static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
