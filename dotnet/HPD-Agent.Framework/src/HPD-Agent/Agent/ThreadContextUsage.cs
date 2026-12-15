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
    public long? LastObservedInputTokens { get; init; }
    public long? EstimatedInputTokens { get; init; }
    public long? EffectiveInputTokens { get; init; }
    /// <summary>
    /// <see cref="EffectiveInputTokens"/> divided by the model's usable input limit
    /// (<c>ModelLimits.EffectiveInputTokens</c>: the per-request input limit when known, else the context window).
    /// Not clamped, so a value above 1 means the thread no longer fits. Null when that limit is unknown or not
    /// positive.
    /// </summary>
    public double? UsageRatio { get; init; }
    public bool IsEstimate { get; init; }

    /// <summary>
    /// Where the numbers came from: <c>rough-message-estimate</c> when no model was looked up,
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
        return BuildAsync(thread, null, null, lookedUp: false, cancellationToken);
    }

    /// <summary>
    /// Estimates the thread and measures it against <paramref name="model"/>'s limits.
    /// </summary>
    /// <param name="thread">The thread, projected for the model's context.</param>
    /// <param name="runConfig">The run configuration the estimate is for.</param>
    /// <param name="model">The chat model's descriptor, or null when none could be resolved.</param>
    /// <param name="modelUnavailableReason">A short code saying why <paramref name="model"/> is null.</param>
    /// <param name="cancellationToken">Cancels the estimate.</param>
    public ValueTask<ThreadContextUsage> EstimateAsync(
        Thread thread,
        AgentRunConfig runConfig,
        HPD.Agent.Providers.ModelDescriptor? model,
        string? modelUnavailableReason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runConfig);
        return BuildAsync(thread, model, modelUnavailableReason, lookedUp: true, cancellationToken);
    }

    private static ValueTask<ThreadContextUsage> BuildAsync(
        Thread thread,
        HPD.Agent.Providers.ModelDescriptor? model,
        string? unavailableReason,
        bool lookedUp,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(thread);
        cancellationToken.ThrowIfCancellationRequested();

        const string baseSource = "rough-message-estimate";
        var estimated = EstimateInputTokens(thread.Messages);
        var limit = model?.Limits?.EffectiveInputTokens;
        double? ratio = limit is > 0 ? (double)estimated / limit.Value : null;

        var source = !lookedUp ? baseSource
            : ratio is not null ? baseSource + "+model-catalog"
            : model is null ? baseSource + "; " + (unavailableReason ?? "no-model-descriptor")
            : baseSource + "; no-model-limits";

        return ValueTask.FromResult(new ThreadContextUsage
        {
            SessionId = thread.SessionId,
            ThreadId = thread.Id,
            ProviderKey = model?.Key.ProviderKey,
            ModelId = model?.Key.ModelName,
            ContextWindow = model?.Limits?.ContextWindow,
            LastObservedInputTokens = null,
            EstimatedInputTokens = estimated,
            EffectiveInputTokens = estimated,
            UsageRatio = ratio,
            IsEstimate = true,
            Source = source
        });
    }

    /// <summary>Estimates message content only; does not include tools or provider tokenization.</summary>
    public static long EstimateInputTokens(IEnumerable<ChatMessage> messages)
    {
        long chars = 0;
        foreach (var message in messages)
            chars += EstimateChars(message);

        return Math.Max(1, (long)Math.Ceiling(chars / 4.0));
    }

    private static int EstimateChars(ChatMessage message)
    {
        var total = 0;
        foreach (var content in message.Contents)
        {
            total += content switch
            {
                TextContent text => text.Text?.Length ?? 0,
                FunctionCallContent call => (call.Name?.Length ?? 0) + EstimateFunctionArguments(call.Arguments),
                FunctionResultContent result => (result.CallId?.Length ?? 0) + (result.Result?.ToString()?.Length ?? 0),
                DataContent data => data.Name?.Length ?? data.MediaType?.Length ?? 16,
                UriContent uri => (uri.Uri?.ToString().Length ?? 0) + (uri.MediaType?.Length ?? 0),
                _ => content.ToString()?.Length ?? 8
            };
        }

        return total;
    }

    private static int EstimateFunctionArguments(
        IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        if (arguments is null)
            return 0;

        var total = 0;
        foreach (var (key, value) in arguments)
            total += key.Length + (value?.ToString()?.Length ?? 0);

        return total;
    }
}
