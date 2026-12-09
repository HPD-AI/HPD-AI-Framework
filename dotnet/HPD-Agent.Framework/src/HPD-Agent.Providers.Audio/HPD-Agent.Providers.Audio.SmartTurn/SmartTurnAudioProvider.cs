// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using HPD.Audio.TurnDetection;
using HPD.Audio.TurnDetection.SmartTurn;
using System.Text.Json;

namespace HPD.Agent.Providers.Audio.SmartTurn;

/// <summary>
/// The agent's end-of-turn provider for Pipecat Smart Turn v3 (<see cref="AgentClientsConfig.EndOfTurn"/>): an
/// <see cref="IEndOfTurnDetector"/> over the process's shared detector for the configured
/// <see cref="SmartTurnEndOfTurnOptions"/> (<see cref="SmartTurnDetector.Shared"/>).
/// </summary>
/// <remarks>
/// Smart Turn keeps no state between requests, so one detector serves every call: the family's lifetime is a reusable
/// client. The model loads once per process for each model file, digest and thread count, the same one a call uses when
/// the agent configures no end-of-turn provider, and detections through it are serialized.
/// </remarks>
[HpdProvider(Key, "Smart Turn")]
[HpdProviderBackend("local", ProviderAuthenticationKind.Anonymous, IsDefaultBackend = true, IsDefaultAuthentication = true)]
[HpdProviderFamily(ProviderClientFamily.EndOfTurnDetection, Lifetime = ProviderFamilyLifetime.ReusableClient)]
[HpdProviderPayload(ProviderClientFamily.EndOfTurnDetection, ProviderPayloadKind.Configuration,
    typeof(SmartTurnEndOfTurnOptions), typeof(SmartTurnJsonContext))]
public sealed class SmartTurnAudioProvider : IProvider, IProviderClientFactory<IEndOfTurnDetector>
{
    /// <summary>The provider key, <c>smart-turn</c>.</summary>
    public const string Key = "smart-turn";

    /// <summary>The model name the provider reports.</summary>
    public const string DefaultModel = "smart-turn-v" + SmartTurnModelArtifact.Version;

    /// <inheritdoc />
    public string ProviderKey => Key;

    /// <inheritdoc />
    public string DisplayName => "Smart Turn";

    /// <inheritdoc />
    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return ProviderClientCredentialBinding.ConstructionTime;
    }

    /// <inheritdoc />
    public ValueTask<ProviderClientConstruction<IEndOfTurnDetector>> CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (context.EffectiveConfig.Family != ProviderClientFamily.EndOfTurnDetection)
            throw new ArgumentException("The effective provider family is not end-of-turn detection.", nameof(context));
        var validation = ValidateConfiguration(context.EffectiveConfig);
        if (!validation.IsValid)
            throw new ArgumentException(string.Join(" ", validation.Errors.Select(static issue => issue.Message)), nameof(context));

        // The shared detector outlives the agent's client cache: releasing the client leaves it loaded.
        return ValueTask.FromResult(new ProviderClientConstruction<IEndOfTurnDetector>
        {
            Client = GetDetector(ReadOptions(context.EffectiveConfig)),
            Owner = ProviderClientConstructionUtilities.Own()
        });
    }

    /// <summary>The process's shared Smart Turn detector for <paramref name="options"/>.</summary>
    /// <param name="options">The settings, or null for the defaults (the model shipped with HPD-Audio.TurnDetection.SmartTurn).</param>
    /// <exception cref="FileNotFoundException">There is no model file at the path; the message says where to get it.</exception>
    /// <exception cref="InvalidDataException">The file's digest differs, or the model's input is not Smart Turn's.</exception>
    public static SmartTurnDetector GetDetector(SmartTurnEndOfTurnOptions? options = null)
    {
        options ??= new SmartTurnEndOfTurnOptions();
        return SmartTurnDetector.Shared(new SmartTurnOptions
        {
            ModelPath = options.ModelPath,
            ModelSha256 = options.ModelSha256,
            IntraOpThreads = options.IntraOpThreads
        });
    }

    /// <inheritdoc />
    public ProviderMetadata GetMetadata() => new()
    {
        ProviderKey = Key,
        DisplayName = DisplayName,
        DocumentationUri = new Uri("https://github.com/pipecat-ai/smart-turn"),
        Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
        {
            [ProviderClientFamily.EndOfTurnDetection] = new()
            {
                Family = ProviderClientFamily.EndOfTurnDetection,
                Lifetime = ProviderFamilyLifetime.ReusableClient,
                DefaultModelId = DefaultModel,
                SupportedModels = [DefaultModel],
                Capabilities = new Dictionary<string, object?>
                {
                    ["InputSampleRate"] = EndOfTurnAudio.SampleRate,
                    ["MaximumAudioSeconds"] = 8,
                    ["ReadsTranscript"] = false,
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
        if (config.Family != ProviderClientFamily.EndOfTurnDetection)
            errors.Add(new ProviderValidationIssue("provider.family_unsupported", "family", $"Smart Turn does not support provider family '{config.Family}'."));
        SmartTurnEndOfTurnOptions? options = null;
        try
        {
            options = ReadOptions(config);
        }
        catch (JsonException)
        {
            errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig", "The Smart Turn provider configuration is not valid SmartTurnEndOfTurnOptions."));
        }
        if (options is not null)
        {
            if (options.ModelPath is { } path && (string.IsNullOrWhiteSpace(path) || !File.Exists(path)))
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig.modelPath", $"There is no Smart Turn model at '{path}'."));
            if (!IsSha256(options.ModelSha256))
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig.modelSha256", "ModelSha256 must be exactly 64 lowercase hexadecimal characters."));
            if (options.IntraOpThreads is < 1 or > 64)
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig.intraOpThreads", "IntraOpThreads must be between 1 and 64."));
        }
        return errors.Count == 0 ? ProviderValidationResult.Success() : ProviderValidationResult.Failure(errors.ToArray());
    }

    /// <inheritdoc />
    public IProviderErrorHandler CreateErrorHandler() => SmartTurnErrorHandler.Instance;

    // No configuration means the defaults: the shipped model.
    private static SmartTurnEndOfTurnOptions ReadOptions(EffectiveProviderClientConfig configuration) =>
        configuration.ProviderConfiguration.CanonicalPayload.IsDefaultOrEmpty
            ? new SmartTurnEndOfTurnOptions()
            : JsonSerializer.Deserialize(
                configuration.ProviderConfiguration.CanonicalPayload.AsSpan(),
                SmartTurnJsonContext.Default.SmartTurnEndOfTurnOptions) ?? new SmartTurnEndOfTurnOptions();

    private static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
