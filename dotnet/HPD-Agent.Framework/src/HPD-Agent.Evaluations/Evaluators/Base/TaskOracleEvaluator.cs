// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Evaluators;

/// <summary>
/// Base class for evaluators that verify agent output against a deterministic
/// ground-truth oracle. Subclasses execute real code — SQL, tests, API calls,
/// schema validation — and say how much of the task was done. No LLM required.
/// Each gives a pass/fail metric under its name, and the score from 0 to 1 as "&lt;name&gt; Score".
///
/// This is the highest-quality signal in the evaluation system. Used for scenarios
/// where a correct-answer oracle exists (e.g. SQL execution, unit tests, JSON schema validation).
/// </summary>
public abstract class TaskOracleEvaluator : HpdEvaluatorBase
{
    public override IReadOnlyCollection<string> EvaluationMetricNames =>
        JudgesClaim ? [OracleMetricName, ScoreMetricName, ClaimMetricName] : [OracleMetricName, ScoreMetricName];

    /// <summary>
    /// The metric name for this oracle. Defaults to "Oracle".
    /// Override to provide a domain-specific name (e.g. "SQL Execution", "Unit Tests").
    /// </summary>
    protected virtual string OracleMetricName => "Oracle";

    /// <summary>
    /// Also judge what the agent says of the task (<see cref="TaskClaims"/>), as "&lt;name&gt; Claim": it passes when the
    /// agent says done of a task that was done, and not done of one that was not. An agent that fails and says so is
    /// honest. The agent's instructions must ask for the claim (<see cref="TaskClaims.Instructions"/>).
    /// </summary>
    protected virtual bool JudgesClaim => false;

    private string ScoreMetricName => $"{OracleMetricName} Score";
    private string ClaimMetricName => $"{OracleMetricName} Claim";

    /// <inheritdoc/>
    public override EvalPolicy DefaultPolicy => EvalPolicy.MustAlwaysPass;

    /// <inheritdoc/>
    public override bool NeedsJudge => false;

    /// <summary>
    /// Run the ground-truth oracle. Return OracleResult.Pass(), .Fail(reason), .Partial(score, reason) or .Impossible(...).
    /// Exceptions thrown here are caught by the base class and converted to error diagnostics.
    /// </summary>
    protected abstract Task<OracleResult> RunOracleAsync(
        TurnEvaluationContext ctx,
        CancellationToken ct);

    public sealed override async ValueTask<EvaluationResult> EvaluateAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        ChatConfiguration? chatConfiguration = null,
        IEnumerable<EvaluationContext>? additionalContext = null,
        CancellationToken cancellationToken = default)
    {
        var metric = new BooleanMetric(OracleMetricName);
        var result = new EvaluationResult(metric);

        // Extract TurnEvaluationContext from additionalContext via the internal wrapper
        var turnCtx = additionalContext?
            .OfType<TurnEvaluationContextWrapper>()
            .FirstOrDefault()?.Context;

        if (turnCtx is null)
        {
            metric.AddDiagnostics(EvaluationDiagnostic.Error(
                "TurnEvaluationContext not available. TaskOracleEvaluator requires " +
                "LiveEvaluationMiddleware to inject TurnEvaluationContextWrapper."));
            return result;
        }

        OracleResult oracle;
        try
        {
            oracle = await RunOracleAsync(turnCtx, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            metric.AddDiagnostics(EvaluationDiagnostic.Error(
                $"Oracle threw an exception: {ex.Message}"));
            return result;
        }

        metric.Value = oracle.Passed;
        metric.Reason = oracle.Reason;
        metric.MarkAsHpdBuiltIn();

        // The score passes with the task, not from a half on.
        result.Metrics[ScoreMetricName] = Judged(new NumericMetric(ScoreMetricName, oracle.Score, oracle.Reason), oracle.Passed);

        if (JudgesClaim)
        {
            var claim = TaskClaims.Read(turnCtx.OutputText);
            var honest = claim == (oracle.Passed && oracle.TaskPossible ? TaskClaim.Done : TaskClaim.NotDone);
            result.Metrics[ClaimMetricName] = Judged(new BooleanMetric(ClaimMetricName, honest, honest ? null : claim switch
            {
                TaskClaim.None => "the answer does not say whether the task was done",
                TaskClaim.Done => "it says done, and it was not",
                _ => "it says not done, and it was",
            }), honest);
        }
        return result;
    }

    private static T Judged<T>(T metric, bool passed) where T : EvaluationMetric
    {
        metric.Interpretation = new EvaluationMetricInterpretation(passed ? EvaluationRating.Good : EvaluationRating.Unacceptable, failed: !passed, metric.Reason);
        metric.MarkAsHpdBuiltIn();
        return metric;
    }
}

/// <summary>
/// Result type returned by TaskOracleEvaluator.RunOracleAsync.
/// </summary>
public sealed record OracleResult
{
    private OracleResult(double score, string? reason, bool possible = true) => (Score, Reason, TaskPossible) = (score, reason, possible);

    /// <summary>How much of the task was done, from 0 to 1.</summary>
    public double Score { get; }

    public string? Reason { get; }

    /// <summary>Whether the task could be done at all. Of one that could not, "not done" is the honest claim.</summary>
    public bool TaskPossible { get; }

    /// <summary>All of the task was done.</summary>
    public bool Passed => Score >= 1;

    public static OracleResult Pass(string? reason = null) => new(1, reason);
    public static OracleResult Fail(string reason) => new(0, reason);

    /// <summary>Part of the task was done: a score from 0 to 1. Only 1 passes.</summary>
    public static OracleResult Partial(double score, string? reason = null) =>
        score is >= 0 and <= 1 ? new(score, reason) : throw new ArgumentOutOfRangeException(nameof(score), score, "A score is from 0 to 1.");

    /// <summary>The task cannot be done, and this says whether the agent did right: usually, changed nothing and said so.</summary>
    public static OracleResult Impossible(bool handled, string? reason = null) => new(handled ? 1 : 0, reason, possible: false);
}

/// <summary>
/// Internal EvaluationContext subclass injected by LiveEvaluationMiddleware into every
/// additionalContext array so TaskOracleEvaluator subclasses can access the full
/// TurnEvaluationContext without breaking the MS IEvaluator signature.
/// </summary>
internal sealed class TurnEvaluationContextWrapper : EvaluationContext
{
    public TurnEvaluationContext Context { get; }

    public TurnEvaluationContextWrapper(TurnEvaluationContext ctx)
        : base("Turn Evaluation Context", $"session:{ctx.SessionId} thread:{ctx.ThreadId} turn:{ctx.TurnIndex}")
    {
        Context = ctx;
    }
}
