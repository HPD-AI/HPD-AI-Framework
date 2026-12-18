using System.Collections.Immutable;
using System.Text.Json.Serialization;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Provider selection and portable defaults for Chat: the model, its sampling settings and the provider's request options. One type serves the
/// agent definition and a run; a member a run leaves unset inherits the layer beneath, and the code-supplied wrappers
/// (<see cref="Middleware"/>) are definition only. A run that names a <see cref="Provider"/> starts the family fresh: nothing of the lower
/// layers is carried to the new provider.
/// </summary>
[AgentConfig(Section = "chat")]
[JsonConverter(typeof(SettingsJsonConverter<ChatClientSettings>))]
public sealed partial record ChatClientSettings : IProviderClientSettings, ISettingsLayering<ChatClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [SettingsLocal, RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [SettingsLocal, RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <summary>
    /// Temperature (0.0-2.0). Higher = more creative, lower = more deterministic.
    /// Unset = use the layer beneath.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial double? Temperature { get; init; }

    /// <summary>
    /// Top-P (nucleus) sampling (0.0-1.0). Controls diversity of output.
    /// Unset = use the layer beneath.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial double? TopP { get; init; }

    /// <summary>
    /// Top-K sampling. The number of most probable tokens that the model considers when generating the next part of the text.
    /// This property reduces the probability of generating nonsense. A higher value gives more diverse answers, while a lower value is more conservative.
    /// Unset = use the layer beneath.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial int? TopK { get; init; }

    /// <summary>
    /// Maximum output tokens for this run.
    /// Unset = use the layer beneath.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial int? MaxOutputTokens { get; init; }

    /// <summary>
    /// Frequency penalty (-2.0 to 2.0). Reduces repetition.
    /// Unset = use the layer beneath.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial double? FrequencyPenalty { get; init; }

    /// <summary>
    /// Presence penalty (-2.0 to 2.0). Encourages new topics.
    /// Unset = use the layer beneath.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial double? PresencePenalty { get; init; }

    /// <summary>
    /// Random seed for deterministic generation where supported.
    /// Unset = use the layer beneath.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial long? Seed { get; init; }

    /// <summary>Stop sequences that signal end of generation. A run that sets them replaces the lower layer's list; an empty list sends none.</summary>
    [RunConfig(Combine.Replace)] public partial ImmutableArray<string> StopSequences { get; init; }

    /// <summary>
    /// Reasoning options for the chat request.
    /// Controls how much computational effort the model should put into reasoning
    /// and how that reasoning should be exposed. A run that sets it replaces the whole value.
    /// </summary>
    /// <remarks>
    /// Use <see cref="ReasoningEffort"/> values: None, Low, Medium, High, ExtraHigh.
    /// Use <see cref="ReasoningOutput"/> values: None, Summary, Full.
    /// </remarks>
    [RunConfig(Combine.Replace)] public partial ReasoningOptions? Reasoning { get; init; }

    /// <summary>Provider-specific operation options for the selected Chat provider. A run replaces them as a whole; they are bound out of band, so they are not part of the wire document.</summary>
    [SettingsLocal, RunConfig(Combine.Replace)] public partial IChatRequestOptions? ProviderOptions { get; init; }

    /// <summary>Gets a response format the runtime sets for one structured-output run. Never part of a definition.</summary>
    [SettingsLocal, RunConfig(Combine.Replace)] internal partial ChatResponseFormat? RuntimeResponseFormat { get; init; }

    /// <summary>Gets a code-supplied Chat client used instead of one the provider creates.</summary>
    [ProcessLocal]
    [SettingsLocal, RunConfig(Combine.Replace)] public partial ClientOverride<IChatClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every Chat client the agent resolves.
    /// The first wrapper is outermost. Definition only: the wrappers shape the client built with the agent, so a run cannot set them.
    /// </summary>
    [ProcessLocal]
    [SettingsLocal] public partial ImmutableArray<Func<IChatClient, IServiceProvider?, IChatClient>> Middleware { get; init; }

    /// <summary>
    /// Gets a code-supplied callback that adjusts the final <see cref="ChatOptions"/> before each
    /// model call. Typed provider options remain the serializable way to set chat options.
    /// </summary>
    [ProcessLocal]
    [SettingsLocal, RunConfig(Combine.Replace)] public partial Action<ChatOptions>? ConfigureOptions { get; init; }

    /// <summary>Creates settings with no member set.</summary>
    public ChatClientSettings() { }

    /// <summary>Creates settings from Microsoft.Extensions.AI.ChatOptions; only the options that carry a value are set.</summary>
    /// <param name="options">The ChatOptions to convert from</param>
    public ChatClientSettings(ChatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Temperature is { } temperature) Temperature = temperature;
        if (options.TopP is { } topP) TopP = topP;
        if (options.TopK is { } topK) TopK = topK;
        if (options.MaxOutputTokens is { } maxOutputTokens) MaxOutputTokens = maxOutputTokens;
        if (options.FrequencyPenalty is { } frequencyPenalty) FrequencyPenalty = frequencyPenalty;
        if (options.PresencePenalty is { } presencePenalty) PresencePenalty = presencePenalty;
        if (options.Seed is { } seed) Seed = seed;
        if (options.ModelId is { } modelId) ModelName = modelId;
        if (options.StopSequences is { } stopSequences) StopSequences = [.. stopSequences];
        if (ReasoningOptions.FromMicrosoftReasoningOptions(options.Reasoning) is { } reasoning) Reasoning = reasoning;
    }

    /// <inheritdoc />
    ChatClientSettings? ISettingsLayering<ChatClientSettings>.LayerOver(ChatClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: false);

    /// <summary>
    /// Converts to Microsoft.Extensions.AI.ChatOptions for internal use.
    /// Returns null if no overrides are specified.
    /// </summary>
    public ChatOptions? ToMicrosoftChatOptions()
    {
        if (Temperature == null && TopP == null && TopK == null && MaxOutputTokens == null &&
            FrequencyPenalty == null && PresencePenalty == null &&
            Seed == null &&
            string.IsNullOrEmpty(ModelName) && StopSequences.Length == 0 &&
            Reasoning == null && RuntimeResponseFormat == null &&
            ProviderOptions == null)
        {
            return null;  // No overrides
        }

        var options = new ChatOptions();

        if (Temperature.HasValue)
            options.Temperature = (float)Temperature.Value;
        if (TopP.HasValue)
            options.TopP = (float)TopP.Value;
        if (TopK.HasValue)
            options.TopK = TopK.Value;
        if (MaxOutputTokens.HasValue)
            options.MaxOutputTokens = MaxOutputTokens.Value;
        if (FrequencyPenalty.HasValue)
            options.FrequencyPenalty = (float)FrequencyPenalty.Value;
        if (PresencePenalty.HasValue)
            options.PresencePenalty = (float)PresencePenalty.Value;
        if (Seed.HasValue)
            options.Seed = Seed.Value;
        if (!string.IsNullOrEmpty(ModelName))
            options.ModelId = ModelName;

        if (StopSequences.Length > 0)
        {
            options.StopSequences = [.. StopSequences];
        }

        if (Reasoning != null)
            options.Reasoning = Reasoning.ToMicrosoftReasoningOptions();

        if (RuntimeResponseFormat != null)
            options.ResponseFormat = RuntimeResponseFormat;

        ProviderOptions?.ApplyTo(options);

        return options;
    }

    /// <summary>
    /// Merges these options with existing ChatOptions.
    /// This options instance takes precedence over base options.
    /// </summary>
    /// <param name="baseOptions">Base options to merge with (can be null)</param>
    /// <returns>Merged ChatOptions, or null if both are empty</returns>
    public ChatOptions? MergeWith(ChatOptions? baseOptions)
    {
        var thisOptions = ToMicrosoftChatOptions();

        if (thisOptions == null && baseOptions == null)
            return null;

        if (thisOptions == null)
            return baseOptions;

        if (baseOptions == null)
            return thisOptions;

        var merged = baseOptions.Clone();
        merged.Temperature = thisOptions.Temperature ?? baseOptions.Temperature;
        merged.TopP = thisOptions.TopP ?? baseOptions.TopP;
        merged.TopK = thisOptions.TopK ?? baseOptions.TopK;
        merged.MaxOutputTokens = thisOptions.MaxOutputTokens ?? baseOptions.MaxOutputTokens;
        merged.FrequencyPenalty = thisOptions.FrequencyPenalty ?? baseOptions.FrequencyPenalty;
        merged.PresencePenalty = thisOptions.PresencePenalty ?? baseOptions.PresencePenalty;
        merged.ModelId = thisOptions.ModelId ?? baseOptions.ModelId;
        merged.StopSequences = thisOptions.StopSequences ?? baseOptions.StopSequences;
        merged.Tools = baseOptions.Tools;  // Always from base (tools are agent-level)
        merged.ToolMode = baseOptions.ToolMode;
        merged.Reasoning = thisOptions.Reasoning ?? baseOptions.Reasoning;
        merged.Seed = thisOptions.Seed ?? baseOptions.Seed;

        // Merge additional properties
        if (baseOptions.AdditionalProperties?.Count > 0 || thisOptions.AdditionalProperties?.Count > 0)
        {
            merged.AdditionalProperties = new AdditionalPropertiesDictionary();

            // Base first
            if (baseOptions.AdditionalProperties != null)
            {
                foreach (var kvp in baseOptions.AdditionalProperties)
                {
                    merged.AdditionalProperties[kvp.Key] = kvp.Value;
                }
            }

            // Override with this
            if (thisOptions.AdditionalProperties != null)
            {
                foreach (var kvp in thisOptions.AdditionalProperties)
                {
                    merged.AdditionalProperties[kvp.Key] = kvp.Value;
                }
            }
        }

        return merged;
    }
}
