// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using HPD.Agent.Evaluations.Integration;

namespace HPD.Agent.Evaluations.Evaluators;

/// <summary>
/// HPD's extension of the MS IEvaluator interface. Adds versioning so that evaluator
/// prompt changes can be tracked independently in IScoreStore without invalidating
/// existing score history.
/// </summary>
public interface IHpdEvaluator : IEvaluator
{
    /// <summary>
    /// Semantic version of this evaluator. Changing the judge prompt, scoring rubric,
    /// or output schema increments the version so old and new scores remain separately
    /// queryable. Defaults to "1.0.0" in the base class.
    /// </summary>
    string Version { get; }
}

/// <summary>
/// Base class for all HPD evaluators. Provides default versioning.
/// Implementors override Version when their scoring logic changes.
/// </summary>
public abstract class HpdEvaluatorBase : IHpdEvaluator
{
    public virtual string Version => "1.0.0";

    public abstract IReadOnlyCollection<string> EvaluationMetricNames { get; }

    /// <summary>Whether it judges the turn against the ones before it, so that there is nothing to judge in the first.</summary>
    internal virtual bool NeedsPriorTurns => false;

    /// <summary>Says so in <paramref name="result"/> when there is nothing to judge: a judge that is told of no earlier turns gives a score all the same.</summary>
    internal bool HasNothingToJudge(EvaluationResult result, IEnumerable<EvaluationContext>? additionalContext)
    {
        if (!NeedsPriorTurns || EvaluationExecutionHelpers.HasPriorTurns(additionalContext))
            return false;
        foreach (var metric in result.Metrics.Values)
            metric.Interpretation = new(EvaluationRating.Inconclusive, failed: true, "There are no earlier turns to judge it against.");
        return true;
    }

    public abstract ValueTask<EvaluationResult> EvaluateAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        ChatConfiguration? chatConfiguration = null,
        IEnumerable<EvaluationContext>? additionalContext = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Base class for deterministic evaluators that never make LLM calls.
/// Seals away the chatConfiguration parameter — deterministic subclasses never see it.
/// All Section 4.2 evaluators extend this class.
/// </summary>
public abstract class HpdDeterministicEvaluatorBase : HpdEvaluatorBase
{
    public sealed override ValueTask<EvaluationResult> EvaluateAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        ChatConfiguration? chatConfiguration = null,
        IEnumerable<EvaluationContext>? additionalContext = null,
        CancellationToken cancellationToken = default)
        => EvaluateDeterministicAsync(messages, modelResponse, additionalContext, cancellationToken);

    protected abstract ValueTask<EvaluationResult> EvaluateDeterministicAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        IEnumerable<EvaluationContext>? additionalContext,
        CancellationToken cancellationToken);
}

/// <summary>
/// Internal extension methods for HPD evaluator metric metadata.
/// Replicates the internal MS BuiltInMetricUtilities.MarkAsBuiltIn() behavior so HPD
/// evaluators appear in the MS HTML report viewer as built-in evaluators.
/// </summary>
internal static class HpdEvalMetricExtensions
{
    internal static void MarkAsHpdBuiltIn(this EvaluationMetric metric)
        => metric.AddOrUpdateMetadata("built-in-eval", "True");

    internal static void MarkAllMetricsAsHpdBuiltIn(this EvaluationResult result)
        => result.AddOrUpdateMetadataInAllMetrics("built-in-eval", "True");
}
