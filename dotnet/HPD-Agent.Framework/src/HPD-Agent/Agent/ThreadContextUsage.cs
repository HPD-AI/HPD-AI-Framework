using Microsoft.Extensions.AI;

namespace HPD.Agent;

public interface IThreadContextUsageEstimator
{
    ValueTask<ThreadContextUsage> EstimateAsync(
        Thread thread,
        AgentRunConfig runConfig,
        CancellationToken cancellationToken = default);
}

public sealed record ThreadContextUsage
{
    public string SessionId { get; init; } = "";
    public string ThreadId { get; init; } = "";
    public string? ProviderKey { get; init; }
    public string? ModelId { get; init; }
    /// <summary>
    /// The model's total context window in tokens (input and output together) from the model catalog; null when no
    /// model descriptor or no window is known. Widened from <c>int?</c> to match <c>ModelLimits.ContextWindow</c>
    /// (<c>long?</c>) so no catalog value is clamped; the JSON number is unchanged.
    /// </summary>
    public long? ContextWindow { get; init; }
    /// <summary>
    /// The input tokens the provider reported for the thread's latest anchoring model call (a succeeded chat call that
    /// recorded a context anchor), whether or not that call still anchors the thread's next request; null when none.
    /// </summary>
    public long? LastObservedInputTokens { get; init; }

    /// <summary>The whole model-context request estimated without any anchor (messages only).</summary>
    public long? EstimatedInputTokens { get; init; }

    /// <summary>
    /// The size of the thread's next request: the anchored measurement (<see cref="AnchorInputTokens"/> plus
    /// <see cref="TailTokens"/>) when a valid anchor exists, otherwise <see cref="EstimatedInputTokens"/>.
    /// </summary>
    public long? EffectiveInputTokens { get; init; }

    /// <summary>The provider-reported input tokens of the anchored call; null when the measurement is not anchored.</summary>
    public long? AnchorInputTokens { get; init; }

    /// <summary>Tokens estimated beyond the anchor (the anchored reply and the messages after it); the whole estimate when unanchored.</summary>
    public long? TailTokens { get; init; }

    /// <summary>How <see cref="EffectiveInputTokens"/> was obtained.</summary>
    public ContextUsageConfidence? Confidence { get; init; }
    /// <summary>
    /// <see cref="EffectiveInputTokens"/> divided by the model's usable input limit
    /// (<c>ModelLimits.EffectiveInputTokens</c>: the per-request input limit when known, else the context window).
    /// Not clamped, so a value above 1 means the thread no longer fits. Null when that limit is unknown or not
    /// positive.
    /// </summary>
    public double? UsageRatio { get; init; }
    public bool IsEstimate { get; init; }

    /// <summary>
    /// Where the numbers came from: <c>anchored-provider-usage</c> when the size is a provider-reported anchor plus an
    /// estimated tail, otherwise <c>rough-message-estimate</c> when no model was looked up,
    /// <c>rough-message-estimate+model-catalog</c> when the ratio came from catalog limits, otherwise
    /// <c>rough-message-estimate; </c> followed by why the limit is missing (<c>no-model-descriptor</c>,
    /// <c>no-model-limits</c>, <c>model-lookup-failed</c>, or the reason the caller gave).
    /// </summary>
    public string? Source { get; init; }
}

public sealed class ThreadContextUsageEstimator : IThreadContextUsageEstimator
{
    public ValueTask<ThreadContextUsage> EstimateAsync(
        Thread thread,
        AgentRunConfig runConfig,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runConfig);
        return BuildAsync(thread, null, null, null, lookedUp: false, cancellationToken);
    }

    /// <summary>
    /// Measures the thread's next request against <paramref name="model"/>'s limits.
    /// </summary>
    /// <param name="thread">The thread, projected for the model's context.</param>
    /// <param name="runConfig">The run configuration the measurement is for.</param>
    /// <param name="model">The chat model's descriptor, or null when none could be resolved.</param>
    /// <param name="modelUnavailableReason">A short code saying why <paramref name="model"/> is null.</param>
    /// <param name="latestAnchor">The thread's latest anchoring model call (<see cref="ContextMeasurer.FindLatestAnchor"/>),
    /// or null. It is used only when it is a prefix of the thread under <paramref name="model"/>; the thread's
    /// instructions and tools are not known here and are assumed unchanged from the anchor.</param>
    /// <param name="cancellationToken">Cancels the measurement.</param>
    public ValueTask<ThreadContextUsage> EstimateAsync(
        Thread thread,
        AgentRunConfig runConfig,
        HPD.Agent.Providers.ModelDescriptor? model,
        string? modelUnavailableReason = null,
        AgentTurnFinishedEvent? latestAnchor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runConfig);
        return BuildAsync(thread, model, modelUnavailableReason, latestAnchor, lookedUp: true, cancellationToken);
    }

    private static ValueTask<ThreadContextUsage> BuildAsync(
        Thread thread,
        HPD.Agent.Providers.ModelDescriptor? model,
        string? unavailableReason,
        AgentTurnFinishedEvent? latestAnchor,
        bool lookedUp,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(thread);
        cancellationToken.ThrowIfCancellationRequested();

        var estimated = EstimateInputTokens(thread.Messages);
        var measurement = ContextMeasurer.Measure(
            latestAnchor,
            new ContextMeasurementRequest(thread.Messages, model?.Key.ProviderKey, model?.Key.ModelName));
        var effective = measurement.Confidence is ContextUsageConfidence.Anchored
            ? measurement.EstimatedNextInputTokens
            : estimated;
        var limit = model?.Limits?.EffectiveInputTokens;
        double? ratio = limit is > 0 ? (double)effective / limit.Value : null;

        var baseSource = measurement.Confidence is ContextUsageConfidence.Anchored
            ? "anchored-provider-usage"
            : "rough-message-estimate";
        var source = !lookedUp ? baseSource
            : ratio is not null ? baseSource + "+model-catalog"
            : model is null ? baseSource + "; " + (unavailableReason ?? "no-model-descriptor")
            : baseSource + "; no-model-limits";
        var anchored = measurement.Confidence is ContextUsageConfidence.Anchored;

        return ValueTask.FromResult(new ThreadContextUsage
        {
            SessionId = thread.SessionId,
            ThreadId = thread.Id,
            ProviderKey = model?.Key.ProviderKey,
            ModelId = model?.Key.ModelName,
            ContextWindow = model?.Limits?.ContextWindow,
            LastObservedInputTokens = latestAnchor?.Usage?.InputTokenCount,
            EstimatedInputTokens = estimated,
            EffectiveInputTokens = effective,
            AnchorInputTokens = measurement.AnchorInputTokens,
            TailTokens = anchored ? measurement.TailTokens : estimated,
            Confidence = measurement.Confidence,
            UsageRatio = ratio,
            IsEstimate = !(anchored && measurement.TailTokens == 0),
            Source = source
        });
    }

    /// <summary>Estimates message content only; does not include tools or provider tokenization.</summary>
    public static long EstimateInputTokens(IEnumerable<ChatMessage> messages) =>
        ChatRequestTokenEstimator.EstimateMessages(messages);
}
