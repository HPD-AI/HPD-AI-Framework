using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The size of a whole next request and how it was obtained (proposals 038 and 059). Compaction events report one
/// before and one after the compaction, so a display can show the same number the trigger used.
/// </summary>
/// <param name="Tokens">Estimated input tokens of the request.</param>
/// <param name="Confidence">How the number was obtained.</param>
public sealed record CompactionMeasurement(long Tokens, ContextUsageConfidence Confidence);

/// <summary>
/// What an automatic compaction needs to know about the request it runs for: the size it must reach, the budget it
/// is measured against and how to measure a candidate history. Supplied by the middleware; explicit and fork
/// compaction carry none.
/// </summary>
internal sealed record CompactionAutomaticPlan
{
    /// <summary>The request size selection reduces to, in tokens; null compacts everything outside the protected tail.</summary>
    public long? TargetTokens { get; init; }

    /// <summary>The model's usable input budget for this request; null when unknown or not percentage based.</summary>
    public long? UsableBudgetTokens { get; init; }

    /// <summary>The model the request is sent to.</summary>
    public string? Model { get; init; }

    /// <summary>Measures a message list as the whole next request (anchored when an anchor applies).</summary>
    public Func<IReadOnlyList<ChatMessage>, CompactionMeasurement>? Measure { get; init; }

    /// <summary>
    /// Measures like <see cref="Measure"/> but may ask the request chat client's exact counter first (confidence
    /// Counted). Preferred over <see cref="Measure"/> when set.
    /// </summary>
    public Func<IReadOnlyList<ChatMessage>, CancellationToken, ValueTask<CompactionMeasurement>>? MeasureAsync { get; init; }

    /// <summary>Tokens the replacement summary is expected to take, reserved when projecting the result.</summary>
    public long SummaryReserveTokens { get; init; } = CompactionBudget.DefaultSummaryReserveTokens;
}
