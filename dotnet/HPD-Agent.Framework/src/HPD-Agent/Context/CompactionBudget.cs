using HPD.Agent.Providers;

namespace HPD.Agent;

/// <summary>
/// The usable input budget of a model for one request (proposal 028 section 8). Limits come from the model
/// catalog (039) for the model the request is sent to; nothing here is configured on a policy.
/// </summary>
internal static class CompactionBudget
{
    /// <summary>Output reservation used when neither the request nor the model states one.</summary>
    public const long FallbackOutputReservationTokens = 4_096;

    /// <summary>Safety allowance subtracted from the input ceiling, bounded to <see cref="MaxHeadroomFraction"/> of it.</summary>
    public const long SafetyHeadroomTokens = 1_024;

    /// <summary>Tokens reserved for the replacement summary when projecting the size a compaction leaves.</summary>
    public const long DefaultSummaryReserveTokens = 2_000;

    /// <summary>Bound that keeps the headroom from dominating a small model's budget.</summary>
    public const double MaxHeadroomFraction = 0.05;

    /// <summary>
    /// Computes the usable input budget, or null when the model's input limits are unknown.
    /// </summary>
    /// <remarks>
    /// <code>
    /// output reservation = requested output ?? model output limit ?? min(4096, context window / 4)
    /// input ceiling      = min(input limit, context window - output reservation)   (whichever are known)
    /// headroom           = min(1024, 5% of the ceiling)
    /// usable             = max(0, ceiling - headroom)
    /// </code>
    /// </remarks>
    public static long? UsableInputTokens(ModelLimits? limits, long? requestedOutputTokens)
    {
        if (limits?.EffectiveInputTokens is null)
            return null;

        var reservation = requestedOutputTokens is > 0
            ? requestedOutputTokens.Value
            : limits.OutputTokens is > 0
                ? limits.OutputTokens.Value
                : limits.ContextWindow is { } window
                    ? Math.Min(FallbackOutputReservationTokens, window / 4)
                    : FallbackOutputReservationTokens;

        long ceiling;
        if (limits.InputTokens is { } input && limits.ContextWindow is { } context)
            ceiling = Math.Min(input, context - reservation);
        else if (limits.InputTokens is { } onlyInput)
            ceiling = onlyInput;
        else
            ceiling = limits.ContextWindow!.Value - reservation;

        ceiling = Math.Max(0, ceiling);
        var headroom = Math.Min(SafetyHeadroomTokens, (long)(ceiling * MaxHeadroomFraction));
        return Math.Max(0, ceiling - headroom);
    }

    /// <summary>
    /// The characters of evidence a summarizer request can carry: its usable input budget, less the instructions,
    /// converted with the estimator's ratio. The output reservation is already out of the usable budget. Null when the
    /// summarizer model's limits are unknown, so the configured limit alone applies.
    /// </summary>
    public static int? SummarizerEvidenceCharacters(ModelLimits? limits, long? requestedOutputTokens, string instructions)
    {
        if (UsableInputTokens(limits, requestedOutputTokens) is not { } usable)
            return null;
        var tokens = Math.Max(0, usable - ChatRequestTokenEstimator.EstimateInstructions(instructions));
        return (int)Math.Min(int.MaxValue, tokens * ChatRequestTokenEstimator.BytesPerToken);
    }
}
