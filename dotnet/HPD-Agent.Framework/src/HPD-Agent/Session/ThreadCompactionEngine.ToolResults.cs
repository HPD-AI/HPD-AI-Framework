using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

public sealed partial class ThreadCompactionEngine
{
    /// <summary>The reduction stage's result plus a mapping from original to stub messages.</summary>
    private sealed record StageResult(ToolResultReductionOutcome Outcome)
    {
        public int ReducedResults => Outcome.ReducedResults;
        public long TokensSaved => Outcome.TokensSaved;

        public IReadOnlyList<ChatMessage> ApplyTo(IReadOnlyList<ChatMessage> messages)
        {
            if (!Outcome.Changed)
                return messages;
            var map = new Dictionary<ChatMessage, ChatMessage>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < Outcome.Originals.Count; i++)
                map[Outcome.Originals[i]] = Outcome.Replacements[i];
            return messages.Select(m => map.TryGetValue(m, out var copy) ? copy : m).ToList();
        }
    }

    private static StageResult ReduceToolResults(
        CompactionSpecification specification,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ChatMessage> selected)
    {
        if (specification.ToolResults is not { } options)
            return new StageResult(new ToolResultReductionOutcome(messages, 0, 0, [], []));
        var candidates = new HashSet<ChatMessage>(selected, ReferenceEqualityComparer.Instance);
        return new StageResult(ToolResultReducer.Reduce(messages, options, candidates));
    }

    /// <summary>
    /// Whether the reduced history already fits the target. An explicit message-token target compares the reduced
    /// messages; an automatic plan's request target compares the measured request less the tokens the stage saved.
    /// </summary>
    private static async ValueTask<bool> ReductionReachesTargetAsync(
        ThreadCompactionContext context, StageResult reduction, CancellationToken cancellationToken)
    {
        if (context.TargetMessageTokens is { } messageTarget)
            return ChatRequestTokenEstimator.EstimateMessages(reduction.Outcome.Messages) <= messageTarget;
        if (context.Automatic is { TargetTokens: { } requestTarget } plan)
            return (await MeasureRequestAsync(context, plan, context.ModelHistory, cancellationToken).ConfigureAwait(false)).Tokens
                - reduction.TokensSaved <= requestTarget;
        return false;
    }

    /// <summary>
    /// When a target is set and the reduced history already fits it, the stub replacements become the whole
    /// checkpoint and the strategy (and any summarizer call) is skipped. The stubs replace a contiguous range of
    /// the original messages in order, so a journal replay places them where the originals stood.
    /// </summary>
    private static async ValueTask<PreparedThreadCompaction?> TryPrepareReductionOnlyAsync(
        ThreadCompactionContext context,
        CompactionSpecification specification,
        StageResult reduction,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ChatMessage> afterPoint,
        ThreadJournalCursor? expectedCursor,
        CancellationToken cancellationToken)
    {
        if (!reduction.Outcome.Changed || !await ReductionReachesTargetAsync(context, reduction, cancellationToken).ConfigureAwait(false))
            return null;

        var first = messages.ToList().FindIndex(m => ReferenceEquals(m, reduction.Outcome.Originals[0]));
        var last = messages.ToList().FindIndex(m => ReferenceEquals(m, reduction.Outcome.Originals[^1]));
        var range = messages.Skip(first).Take(last - first + 1).ToList();
        var replacements = reduction.ApplyTo(range).ToArray();
        var preserved = messages.Where(m => !range.Contains(m) && !afterPoint.Contains(m)).ToList();
        var result = ReplaceRange(context.ModelHistory, range, replacements);

        var compactionId = Guid.NewGuid().ToString("N");
        var checkpoint = (ThreadHistoryCompactionCheckpointEvent)ThreadEventFactory
            .ThreadHistoryCompactionCheckpoint(
                context.Thread.SessionId,
                context.Thread.Id,
                new ThreadHistoryCompactionCheckpointEvent(
                    compactionId,
                    CompactionPointDescriptor.From(specification.Point),
                    CompactionPreservationDescriptor.From(specification.Preservation),
                    GetMessageIds(range),
                    GetMessageIds(preserved),
                    [],
                    GetMessageIds(afterPoint),
                    replacements,
                    CompactionStrategyDescriptor.From(specification.Strategy),
                    DateTimeOffset.UtcNow,
                    null));
        return new PreparedThreadCompaction(
            compactionId,
            expectedCursor,
            specification,
            GetMessageIds(range),
            GetMessageIds(preserved),
            [],
            GetMessageIds(afterPoint),
            result,
            checkpoint,
            reduction.ReducedResults,
            reduction.TokensSaved);
    }
}
