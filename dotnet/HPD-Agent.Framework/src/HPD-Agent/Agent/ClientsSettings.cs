using System.Text.Json.Serialization;
using HPD.Agent.Providers;

namespace HPD.Agent;

/// <summary>
/// Provider-created client-family settings for an agent or a single run. One type serves the agent definition
/// (<see cref="AgentConfig.Clients"/>), provider profiles and a run (<see cref="AgentRunConfig.Clients"/>). Each family is a nested
/// settings group, so a run changes one member of one family (<c>/clients/chat/temperature</c>) without replacing the family. Shared provider
/// defaults live in provider profiles and are merged with family settings when a client family is resolved.
/// </summary>
[AgentConfig(Section = "clients")]
[JsonConverter(typeof(SettingsJsonConverter<ClientsSettings>))]
public sealed partial record ClientsSettings
{
    /// <summary>
    /// Gets the model transport that drives the agent turn, or null to leave it to the next layer: a run's
    /// setting comes before the agent's, the agent's before the runtime default, and <see cref="AgentModelTransportMode.Chat"/>
    /// applies when none is set.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial AgentModelTransportMode? Transport { get; init; }

    /// <summary>Gets Chat client selection and defaults.</summary>
    public partial ChatClientSettings Chat { get; init; } = new();
    /// <summary>Gets text-to-speech client selection and defaults.</summary>
    public partial TextToSpeechClientSettings TextToSpeech { get; init; } = new();
    /// <summary>Gets speech-to-text client selection and defaults.</summary>
    public partial SpeechToTextClientSettings SpeechToText { get; init; } = new();
    /// <summary>Gets realtime client selection and defaults.</summary>
    public partial RealtimeClientSettings Realtime { get; init; } = new();
    /// <summary>Gets image-generation client selection and defaults.</summary>
    public partial ImageGenerationClientSettings ImageGeneration { get; init; } = new();
    /// <summary>Gets embedding client selection and defaults.</summary>
    public partial EmbeddingsClientSettings Embeddings { get; init; } = new();
    /// <summary>Gets hosted-file client selection and defaults.</summary>
    public partial HostedFilesClientSettings HostedFiles { get; init; } = new();
    /// <summary>Gets voice-activity-detection component selection.</summary>
    public partial VoiceActivityClientSettings VoiceActivity { get; init; } = new();
    /// <summary>Gets semantic end-of-turn-detection component selection.</summary>
    public partial EndOfTurnClientSettings EndOfTurn { get; init; } = new();
    /// <summary>Gets decision client selection.</summary>
    public partial DecisionClientSettings Decision { get; init; } = new();
    /// <summary>Gets the model catalog the run falls back on for model details.</summary>
    public partial ModelCatalogClientSettings ModelCatalog { get; init; } = new();

    /// <summary>Gets the settings stored for one provider client family.</summary>
    /// <param name="family">The family to inspect.</param>
    /// <returns>The family's settings, or <see langword="null"/> when this value sets no member of the family.</returns>
    public IProviderClientSettings? GetFamilyConfig(ProviderClientFamily family)
    {
        IProviderClientSettings? value = family switch
        {
            ProviderClientFamily.Chat => Chat,
            ProviderClientFamily.TextToSpeech => TextToSpeech,
            ProviderClientFamily.SpeechToText => SpeechToText,
            ProviderClientFamily.Realtime => Realtime,
            ProviderClientFamily.ImageGeneration => ImageGeneration,
            ProviderClientFamily.Embeddings => Embeddings,
            ProviderClientFamily.HostedFiles => HostedFiles,
            ProviderClientFamily.VoiceActivityDetection => VoiceActivity,
            ProviderClientFamily.EndOfTurnDetection => EndOfTurn,
            ProviderClientFamily.Decision => Decision,
            ProviderClientFamily.ModelCatalog => ModelCatalog,
            _ => null
        };
        return value is not null && ProviderClientSettings.IsSet(value) ? value : null;
    }

    /// <summary>Returns a copy with the settings of one provider client family replaced.</summary>
    /// <param name="family">The family to update.</param>
    /// <param name="config">The new family value, or <see langword="null"/> to clear it; its type must be the family's.</param>
    /// <returns>The updated copy; this value is not changed.</returns>
    public ClientsSettings WithFamilyConfig(ProviderClientFamily family, IProviderClientSettings? config) => family switch
    {
        ProviderClientFamily.Chat => this with { Chat = Require<ChatClientSettings>(config, family) },
        ProviderClientFamily.TextToSpeech => this with { TextToSpeech = Require<TextToSpeechClientSettings>(config, family) },
        ProviderClientFamily.SpeechToText => this with { SpeechToText = Require<SpeechToTextClientSettings>(config, family) },
        ProviderClientFamily.Realtime => this with { Realtime = Require<RealtimeClientSettings>(config, family) },
        ProviderClientFamily.ImageGeneration => this with { ImageGeneration = Require<ImageGenerationClientSettings>(config, family) },
        ProviderClientFamily.Embeddings => this with { Embeddings = Require<EmbeddingsClientSettings>(config, family) },
        ProviderClientFamily.HostedFiles => this with { HostedFiles = Require<HostedFilesClientSettings>(config, family) },
        ProviderClientFamily.VoiceActivityDetection => this with { VoiceActivity = Require<VoiceActivityClientSettings>(config, family) },
        ProviderClientFamily.EndOfTurnDetection => this with { EndOfTurn = Require<EndOfTurnClientSettings>(config, family) },
        ProviderClientFamily.Decision => this with { Decision = Require<DecisionClientSettings>(config, family) },
        ProviderClientFamily.ModelCatalog => this with { ModelCatalog = Require<ModelCatalogClientSettings>(config, family) },
        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown provider client family.")
    };

    /// <summary>
    /// Returns a copy with one family's settings replaced by <paramref name="update"/> applied to the current value (an empty value
    /// when the family sets nothing).
    /// </summary>
    /// <typeparam name="TSettings">The family's settings type.</typeparam>
    /// <param name="family">The family to update.</param>
    /// <param name="update">Returns the new family value.</param>
    /// <returns>The updated copy; this value is not changed.</returns>
    public ClientsSettings UpdateFamilyConfig<TSettings>(ProviderClientFamily family, Func<TSettings, TSettings> update)
        where TSettings : class, IProviderClientSettings, new()
    {
        ArgumentNullException.ThrowIfNull(update);
        var current = ProviderClientSettings.Get(this, family) as TSettings
            ?? throw new ArgumentException($"{family} configuration must be {typeof(TSettings).Name}.", nameof(update));
        return WithFamilyConfig(family, update(current));
    }

    private static TSettings Require<TSettings>(IProviderClientSettings? config, ProviderClientFamily family)
        where TSettings : class, IProviderClientSettings, new()
        => config is null
            ? new TSettings()
            : config as TSettings ?? throw new ArgumentException(
                $"{family} configuration must be {typeof(TSettings).Name}.", nameof(config));
}
