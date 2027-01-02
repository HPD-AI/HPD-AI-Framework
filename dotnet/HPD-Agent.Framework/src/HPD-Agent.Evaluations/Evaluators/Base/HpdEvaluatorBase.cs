// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Evaluators;

/// <summary>
/// HPD's extension of the MS IEvaluator interface. Adds versioning so that evaluator
/// prompt changes can be tracked independently in an IEvaluationStore without invalidating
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

    /// <summary>What a failure means where nobody says so: that the agent is broken, or a point in a trend.</summary>
    EvalPolicy DefaultPolicy => EvalPolicy.TrackTrend;

    /// <summary>Whether it asks a judge, so that one has to be there.</summary>
    bool NeedsJudge => true;
}

/// <summary>
/// Base class for all HPD evaluators. Provides default versioning.
/// Implementors override Version when their scoring logic changes.
/// </summary>
public abstract class HpdEvaluatorBase : IHpdEvaluator
{
    public virtual string Version => "1.0.0";

    /// <inheritdoc/>
    public virtual EvalPolicy DefaultPolicy => EvalPolicy.TrackTrend;

    /// <inheritdoc/>
    public virtual bool NeedsJudge => true;

    /// <summary>From where on its number is good; null when it only measures, or says so itself.</summary>
    internal virtual PassMark? Mark => null;

    public abstract IReadOnlyCollection<string> EvaluationMetricNames { get; }

    /// <summary>Why there is nothing to judge in this turn, so that no judge is asked; null when there is.</summary>
    internal virtual string? NothingToJudge(IEnumerable<EvaluationContext>? additionalContext) => null;

    /// <summary>Says in <paramref name="result"/> that there is nothing to judge, when that is so.</summary>
    internal bool HasNothingToJudge(EvaluationResult result, IEnumerable<EvaluationContext>? additionalContext)
    {
        if (NothingToJudge(additionalContext) is not { } reason)
            return false;
        foreach (var metric in result.Metrics.Values)
            metric.MarkNotApplicable(reason);
        return true;
    }

    /// <summary>Says of each number whether it is good, where the evaluator did not.</summary>
    internal EvaluationResult Interpreted(EvaluationResult result)
    {
        foreach (var metric in result.Metrics.Values)
            if (metric.Interpretation is null)
                Mark?.Apply(metric);
        return result;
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
    /// <inheritdoc/>
    public override EvalPolicy DefaultPolicy => EvalPolicy.MustAlwaysPass;

    /// <inheritdoc/>
    public override bool NeedsJudge => false;

    public sealed override async ValueTask<EvaluationResult> EvaluateAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        ChatConfiguration? chatConfiguration = null,
        IEnumerable<EvaluationContext>? additionalContext = null,
        CancellationToken cancellationToken = default)
        => Interpreted(await EvaluateDeterministicAsync(messages, modelResponse, additionalContext, cancellationToken).ConfigureAwait(false));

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
