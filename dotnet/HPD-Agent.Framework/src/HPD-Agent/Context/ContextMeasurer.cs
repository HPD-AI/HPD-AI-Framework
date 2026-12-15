using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>The next model request, as far as a measurement needs to know it.</summary>
/// <param name="Messages">The messages the request will send, in order.</param>
/// <param name="ProviderKey">Provider the request goes to; null when unknown (an anchor then cannot apply).</param>
/// <param name="ModelId">Model the request asks for; null when unknown (an anchor then cannot apply).</param>
/// <param name="Instructions">The instructions. Null means the caller does not know them, so they are assumed
/// unchanged from the anchor; an empty string means none.</param>
/// <param name="Tools">The visible tool declarations. Null means the caller does not know them, so they are assumed
/// unchanged from the anchor; an empty list means none.</param>
public sealed record ContextMeasurementRequest(
    IReadOnlyList<ChatMessage> Messages,
    string? ProviderKey,
    string? ModelId,
    string? Instructions = null,
    IReadOnlyList<AITool>? Tools = null);

/// <summary>The size of the next request and how it was obtained.</summary>
public sealed record ContextMeasurement
{
    /// <summary>Tokens the next request is expected to send as input.</summary>
    public required long EstimatedNextInputTokens { get; init; }

    /// <summary>The provider-reported input tokens of the anchored call; null when unanchored.</summary>
    public long? AnchorInputTokens { get; init; }

    /// <summary>
    /// Tokens beyond the anchor's reported input: the anchored reply, the messages after it and any instruction or
    /// tool deltas. Equals <see cref="EstimatedNextInputTokens"/> when unanchored.
    /// </summary>
    public required long TailTokens { get; init; }

    public required ContextUsageConfidence Confidence { get; init; }

    /// <summary>Why no anchor was used (for example <c>model_changed</c>); null when anchored or none was offered.</summary>
    public string? AnchorRejectedReason { get; init; }

    /// <summary>The estimator version the estimated parts were made with.</summary>
    public string EstimatorVersion { get; init; } = ChatRequestTokenEstimator.FallbackVersion;
}

/// <summary>
/// Measures the next request as the latest valid anchor plus an estimate of only what lies beyond it (proposal 059).
/// Pure and stateless: the anchor comes from the thread's <c>AGENT_TURN_FINISHED</c> events. Remote counting is never used.
/// </summary>
public static class ContextMeasurer
{
    /// <summary>
    /// The newest model call in <paramref name="threadEvents"/> that can serve as an anchor: a succeeded chat call, an
    /// initial or retry attempt (continuation hops do not anchor until 059 decides how they report input), carrying an
    /// anchor record and a positive reported input size. Validity against a particular request is decided by
    /// <see cref="Measure"/>.
    /// </summary>
    public static AgentTurnFinishedEvent? FindLatestAnchor(IEnumerable<AgentEvent> threadEvents)
    {
        ArgumentNullException.ThrowIfNull(threadEvents);
        AgentTurnFinishedEvent? latest = null;
        foreach (var evt in threadEvents)
        {
            if (evt is AgentTurnFinishedEvent
                {
                    Anchor: not null,
                    Outcome: ProviderOperationOutcome.Succeeded,
                    Family: Providers.ProviderClientFamily.Chat,
                    AttemptKind: ProviderAttemptKind.Initial or ProviderAttemptKind.Retry,
                    Usage.InputTokenCount: > 0
                } candidate &&
                (latest is null || candidate.ThreadSequenceNumber >= latest.ThreadSequenceNumber))
                latest = candidate;
        }
        return latest;
    }

    /// <summary>
    /// Measures <paramref name="request"/>. With a usable <paramref name="anchorEvent"/> the result is the anchor's
    /// reported input, plus the anchored reply, the messages after the anchored prefix, and the change of instructions
    /// or tools when they differ from the anchor's. Without one the whole request is estimated.
    /// </summary>
    /// <param name="anchorEvent">The latest anchor candidate from <see cref="FindLatestAnchor"/>, or null.</param>
    /// <param name="request">The next request.</param>
    public static ContextMeasurement Measure(AgentTurnFinishedEvent? anchorEvent, ContextMeasurementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);

        var rejected = anchorEvent is null ? null : Validate(anchorEvent, request);
        if (anchorEvent is not null && rejected is null)
            return Anchored(anchorEvent, request);

        var whole = ChatRequestTokenEstimator.EstimateRequest(request.Messages, request.Instructions, request.Tools);
        return new ContextMeasurement
        {
            EstimatedNextInputTokens = whole.TotalTokens,
            TailTokens = whole.TotalTokens,
            Confidence = whole.HasUnmeasuredContent ? ContextUsageConfidence.Conservative : ContextUsageConfidence.Estimated,
            AnchorRejectedReason = rejected
        };
    }

    private static string? Validate(AgentTurnFinishedEvent evt, ContextMeasurementRequest request)
    {
        if (evt.Anchor is not { } anchor ||
            evt.Outcome is not ProviderOperationOutcome.Succeeded ||
            evt.Family is not Providers.ProviderClientFamily.Chat ||
            evt.AttemptKind is not (ProviderAttemptKind.Initial or ProviderAttemptKind.Retry) ||
            evt.Usage?.InputTokenCount is not > 0)
            return "anchor_not_usable";
        if (anchor.EstimatorVersion != ChatRequestTokenEstimator.FallbackVersion)
            return "estimator_version_changed";
        if (string.IsNullOrWhiteSpace(request.ModelId) || string.IsNullOrWhiteSpace(request.ProviderKey) ||
            !string.Equals(anchor.ModelId, request.ModelId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(anchor.ProviderKey, request.ProviderKey, StringComparison.OrdinalIgnoreCase))
            return "model_changed";
        if (anchor.MessageCount > request.Messages.Count ||
            ContextFingerprints.MessagePrefix(request.Messages, anchor.MessageCount) != anchor.MessagePrefixFingerprint)
            return "prefix_changed";
        return null;
    }

    private static ContextMeasurement Anchored(AgentTurnFinishedEvent evt, ContextMeasurementRequest request)
    {
        var anchor = evt.Anchor!;
        var usage = evt.Usage!;
        var anchorInput = usage.InputTokenCount!.Value;

        // The reply to the anchored call heads the tail. Its size is never below what the provider reported for the
        // output, less reasoning the provider does not replay (059, Reply).
        var replyEnd = anchor.MessageCount;
        while (replyEnd < request.Messages.Count && request.Messages[replyEnd].Role == ChatRole.Assistant)
            replyEnd++;
        var reply = request.Messages.Skip(anchor.MessageCount).Take(replyEnd - anchor.MessageCount).ToList();
        var replyTokens = 0L;
        if (reply.Count > 0)
        {
            replyTokens = ChatRequestTokenEstimator.EstimateMessages(reply);
            var reportedOutput = usage.OutputTokenCount ?? 0;
            var replaysReasoning = reply.Any(static m => m.Contents.OfType<TextReasoningContent>().Any());
            var floor = replaysReasoning ? reportedOutput : reportedOutput - (usage.ReasoningTokenCount ?? 0);
            replyTokens = Math.Max(replyTokens, Math.Max(0, floor));
        }

        var rest = request.Messages.Skip(replyEnd).ToList();
        var restTokens = rest.Count == 0 ? 0 : ChatRequestTokenEstimator.EstimateMessages(rest);

        long deltas = 0;
        if (request.Instructions is not null &&
            ContextFingerprints.Instructions(request.Instructions) != anchor.InstructionsFingerprint)
            deltas += ChatRequestTokenEstimator.EstimateInstructions(request.Instructions) - anchor.InstructionsEstimate;
        if (request.Tools is not null && ContextFingerprints.ToolSet(request.Tools) != anchor.ToolSetFingerprint)
            deltas += ChatRequestTokenEstimator.EstimateTools(request.Tools) - anchor.ToolSchemaEstimate;

        var tail = Math.Max(-anchorInput, replyTokens + restTokens + deltas);
        return new ContextMeasurement
        {
            EstimatedNextInputTokens = anchorInput + tail,
            AnchorInputTokens = anchorInput,
            TailTokens = tail,
            Confidence = ContextUsageConfidence.Anchored
        };
    }
}
