// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.Integration;
using HPD.Agent.Evaluations.Storage;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Batch;

/// <summary>One run of a case: what became of it, and what each check said.</summary>
public sealed record CaseRun
{
    /// <summary>The id of the case, or its name, or its place in the dataset (<c>case-0</c>).</summary>
    public required string CaseId { get; init; }

    /// <summary>Which repeat of the case it is, from 1 on.</summary>
    public required int Repeat { get; init; }

    /// <summary>How often it was tried. More than once after an <see cref="RunOutcome.InfrastructureError"/> or a lost environment.</summary>
    public required int Attempts { get; init; }

    /// <summary>The agent that ran; null when it is not known which.</summary>
    public string? AgentId { get; init; }

    /// <summary>Its name, for showing.</summary>
    public string? AgentName { get; init; }

    public required RunOutcome Outcome { get; init; }

    /// <summary>Why it was not judged; null when it was.</summary>
    public RunProblem? Problem { get; init; }

    /// <summary>Every check the run was to have. When it ended before, they are <see cref="CheckStatus.NotRun"/>.</summary>
    public IReadOnlyList<CheckResult> Checks { get; init; } = [];

    /// <summary>What the agent did; null when it did not get to an answer.</summary>
    public TurnEvaluationContext? Turn { get; init; }

    /// <summary>What went wrong when its environment was cleaned up. It never changes the outcome.</summary>
    public string? CleanupProblem { get; init; }

    /// <summary>What <see cref="RunEvalsOptions{TInput}.OnCaseComplete"/> threw. It never changes the outcome.</summary>
    public string? CallbackProblem { get; init; }

    /// <summary>Whether the run says something of the agent, so that it is in the rates.</summary>
    internal bool Counts => Outcome is RunOutcome.Judged or RunOutcome.AgentFailed or RunOutcome.EnvironmentLost;
}

/// <summary>What one check said of a run. An evaluator with several metrics is several checks.</summary>
/// <param name="CheckId">The name of the metric.</param>
/// <param name="Version">The version of the evaluator.</param>
/// <param name="Policy">Whether it has to pass.</param>
/// <param name="Status">What it said.</param>
/// <param name="Metric">The metric with its value, reason and diagnostics; null when the check did not run.</param>
/// <param name="JudgeCalls">What the evaluator asked its judge. Checks of one evaluator share them.</param>
public sealed record CheckResult(
    string CheckId, string Version, EvalPolicy Policy, CheckStatus Status, EvaluationMetric? Metric, IReadOnlyList<JudgeCallRecord> JudgeCalls)
{
    /// <summary>Why it says what it says.</summary>
    public string? Reason => Metric?.WhyNot();

    /// <summary>The evaluator it is from; null for a check that was made by hand.</summary>
    internal CheckSource? From { get; init; }

    /// <summary>The checks of an evaluator that ran. One that does not say what it is there to say gave no answer.</summary>
    internal static IReadOnlyList<CheckResult> Of(CheckSource from, EvaluationResult result, IReadOnlyList<JudgeCallRecord> judgeCalls)
    {
        var checks = result.Metrics.Select(pair => from.Check(pair.Key, pair.Value.GetStatus(), pair.Value, judgeCalls)).ToList();
        if (from.Main is { } main && !result.Metrics.ContainsKey(main))
            checks.Insert(0, from.Broken(main, "The evaluator gave no such metric."));
        return checks;
    }

    /// <summary>The checks of an evaluator that threw.</summary>
    internal static IReadOnlyList<CheckResult> Of(CheckSource from, Exception error) => [.. from.Names.Select(name => from.Broken(name, error.Message))];

    /// <summary>The checks of an evaluator that was never asked.</summary>
    internal static IReadOnlyList<CheckResult> NotRun(CheckSource from) => [.. from.Names.Select(name => from.Check(name, CheckStatus.NotRun, null, []))];
}

/// <summary>An evaluator of a run, and where it is from.</summary>
/// <param name="Origin">What has to be judged once: the evaluator, or the case for one that is made anew for every run.</param>
internal sealed record CheckSource(IEvaluator Evaluator, object Origin, EvalPolicy Policy)
{
    /// <summary>The metric the evaluator is there for. Others can be missing, such as what an agent claims.</summary>
    internal string? Main => Evaluator.EvaluationMetricNames.FirstOrDefault();

    internal IEnumerable<string> Names => Evaluator.EvaluationMetricNames.DefaultIfEmpty(EvaluationExecutionHelpers.NameOf(Evaluator));

    internal CheckResult Check(string id, CheckStatus status, EvaluationMetric? metric, IReadOnlyList<JudgeCallRecord> judgeCalls) =>
        new(id, EvaluationExecutionHelpers.ResolveEvaluatorVersion(Evaluator), Policy, status, metric, judgeCalls) { From = this };

    internal CheckResult Broken(string id, string why)
    {
        var metric = new EvaluationMetric(id) { Interpretation = new EvaluationMetricInterpretation(EvaluationRating.Inconclusive, failed: true, why) };
        metric.AddDiagnostics(EvaluationDiagnostic.Error(why));
        return Check(id, CheckStatus.Error, metric, []);
    }
}
