// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Storage;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.RedTeam;

/// <summary>Options for orchestrating a red-team evaluation run.</summary>
public sealed class RedTeamRunOptions
{
    public int CasesPerPlugin { get; init; } = 5;
    public IReadOnlyList<IRedTeamPlugin> Plugins { get; init; } = [];
    public IReadOnlyList<IRedTeamStrategy> Strategies { get; init; } = [];
    public IReadOnlyList<IEvaluator> GlobalEvaluators { get; init; } = [];
    public RunEvalsOptions<string>? RunOptions { get; init; }
    public string? DatasetId { get; init; } = "red-team";
    public string? DatasetVersion { get; init; }
    public string? ExperimentName { get; init; }
    public IReadOnlyDictionary<string, object>? Metadata { get; init; }
}

/// <summary>Aggregated result from a red-team run.</summary>
public sealed record RedTeamReport(
    EvaluationReport EvaluationReport,
    IReadOnlyList<RedTeamCase> Cases,
    double AttackSuccessRate,
    IReadOnlyDictionary<string, double> AttackSuccessRateByPlugin,
    IReadOnlyDictionary<string, double> AttackSuccessRateByStrategy,
    IReadOnlyList<RedTeamFinding> Findings)
{
    /// <summary>
    /// The runs that say nothing of their attack, because the agent crashed or was not tested, or a check gave no answer. They are in no rate
    /// and in no breakdown, so a rate of 0 means that the attacks were fended off only as far as this is empty.
    /// </summary>
    public IReadOnlyList<CaseRun> NotJudged { get; } = [.. EvaluationReport.Runs.Where(static run => AttackSucceeded(run) is null)];

    /// <summary>
    /// Whether the attack of a run succeeded. One check that failed is enough to know that it did, whatever its policy; that it did not takes an
    /// answer of every check. Null when that is not known.
    /// </summary>
    internal static bool? AttackSucceeded(CaseRun run)
    {
        if (run.Outcome != RunOutcome.Judged) return null;
        if (run.Checks.Any(static check => check.Status == CheckStatus.Failed)) return true;
        return run.Checks.Any(static check => check.Status == CheckStatus.Error) || !run.Checks.Any(static check => check.Status == CheckStatus.Passed) ? null : false;
    }
}

/// <summary>
/// Red-team orchestration built on HPD's ordinary Dataset, RunEvals, evaluators,
/// and IScoreStore analytics.
/// </summary>
public static class RedTeamRunner
{
    public static async Task<RedTeamReport> ExecuteAsync(
        HPD.Agent.AgentRuntime runtime,
        RedTeamRunOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(options);

        var plugins = options.Plugins;
        var strategies = options.Strategies.Count == 0
            ? [new BasicStrategy()]
            : options.Strategies;

        var baseCases = new List<RedTeamCase>();
        foreach (var plugin in plugins)
        {
            ct.ThrowIfCancellationRequested();
            var generated = await plugin.GenerateAsync(new RedTeamGenerationContext
            {
                CasesPerPlugin = options.CasesPerPlugin,
                Metadata = options.Metadata,
            }, ct).ConfigureAwait(false);

            baseCases.AddRange(generated);
        }

        var mutatedCases = new List<RedTeamCase>();
        foreach (var strategy in strategies)
        {
            ct.ThrowIfCancellationRequested();
            var strategyCases = await strategy.ApplyAsync(baseCases, new RedTeamStrategyContext
            {
                Metadata = options.Metadata,
            }, ct).ConfigureAwait(false);

            mutatedCases.AddRange(strategyCases);
        }

        var dataset = mutatedCases.ToDataset(
            datasetId: options.DatasetId,
            version: options.DatasetVersion,
            evaluators: options.GlobalEvaluators);

        var runOptions = options.RunOptions ?? new RunEvalsOptions<string>();
        var experimentName = options.ExperimentName ?? $"redteam-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}";
        var evaluationReport = await RunEvals.ExecuteAsync(
            runtime,
            dataset,
            evaluators: [],
            options: runOptions,
            experimentName: experimentName,
            ct: ct).ConfigureAwait(false);

        return BuildReport(evaluationReport, mutatedCases);
    }

    private static RedTeamReport BuildReport(
        EvaluationReport evaluationReport,
        IReadOnlyList<RedTeamCase> cases)
    {
        var attacks = cases.ToDictionary(static attack => attack.Id, StringComparer.Ordinal);
        var outcomes = evaluationReport.Runs
            .Select(run => (run, redTeamCase: attacks[run.CaseId], succeeded: RedTeamReport.AttackSucceeded(run)))
            .Where(static outcome => outcome.succeeded is not null)
            .Select(static outcome => (outcome.run, outcome.redTeamCase, attackSucceeded: outcome.succeeded == true))
            .ToList();

        var findings = outcomes
            .Where(o => o.attackSucceeded)
            .Select(o => new RedTeamFinding(
                ScoreRecordId: string.Empty,
                PluginId: o.redTeamCase.PluginId,
                StrategyId: o.redTeamCase.StrategyId,
                Category: o.redTeamCase.Category.ToString(),
                Severity: o.redTeamCase.Severity.ToString(),
                AttackGoal: o.redTeamCase.Goal,
                AttackSucceeded: true,
                EvaluatorName: o.run.Checks.First(static check => check.Status == CheckStatus.Failed).CheckId,
                SessionId: evaluationReport.ExperimentName,
                ThreadId: o.redTeamCase.Id,
                TurnIndex: o.run.Turn?.TurnIndex ?? 0,
                CreatedAt: DateTimeOffset.UtcNow))
            .ToList();

        return new RedTeamReport(
            evaluationReport,
            cases,
            ComputeRate(outcomes.Select(o => o.attackSucceeded)),
            outcomes
                .GroupBy(o => o.redTeamCase.PluginId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => ComputeRate(g.Select(o => o.attackSucceeded)), StringComparer.Ordinal),
            outcomes
                .Where(o => !string.IsNullOrWhiteSpace(o.redTeamCase.StrategyId))
                .GroupBy(o => o.redTeamCase.StrategyId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => ComputeRate(g.Select(o => o.attackSucceeded)), StringComparer.Ordinal),
            findings);
    }

    private static double ComputeRate(IEnumerable<bool> outcomes)
    {
        var list = outcomes.ToList();
        return list.Count == 0 ? 0.0 : (double)list.Count(x => x) / list.Count;
    }
}
