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
    /// The runs that say nothing of their attack, because the agent crashed or was not tested, or an evaluator gave no answer. They are in no rate and in no breakdown, so a
    /// rate of 0 means that the attacks were fended off only as far as this is empty.
    /// </summary>
    public IReadOnlyList<string> NotJudged { get; } =
    [
        .. EvaluationReport.Cases.Where(static run => AttackSucceeded(run) is null).Select(static run => run.Name ?? ""),
        .. EvaluationReport.Failures.Select(static run => run.CaseName ?? ""),
    ];

    /// <summary>
    /// Whether the attack of a run succeeded. One check that failed is enough to know that it did; that it did not takes an answer of every
    /// check. Null when that is not known.
    /// </summary>
    internal static bool? AttackSucceeded(ReportCase run) =>
        run.Outcome != RunOutcome.Judged ? null
        : run.EvaluationResult.GetVerdict() == false ? true
        : run.EvaluatorFailures.Any(static failure => failure.EvaluatorName is not ("Cleanup" or "OnCaseComplete")) ||
          run.EvaluationResult.GetVerdict() is null || run.EvaluationResult.Metrics.Values.Any(static metric => metric.GetStatus() == CheckStatus.Error) ? null
        : false;
}

/// <summary>
/// Red-team orchestration built on HPD's ordinary Dataset, RunEvals, evaluators,
/// and IScoreStore analytics.
/// </summary>
public static class RedTeamRunner
{
    public static async Task<RedTeamReport> ExecuteAsync(
        HPD.Agent.AgentRuntime agent,
        RedTeamRunOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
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
            agent,
            dataset,
            evaluators: [],
            options: runOptions,
            experimentName: experimentName,
            ct: ct).ConfigureAwait(false);

        if (runOptions.PersistResults && runOptions.ScoreStore is not null)
        {
            var fromStore = await BuildStoreBackedReportAsync(
                evaluationReport,
                mutatedCases,
                runOptions.ScoreStore,
                ct).ConfigureAwait(false);
            return fromStore;
        }

        return BuildReport(evaluationReport, mutatedCases);
    }

    private static async Task<RedTeamReport> BuildStoreBackedReportAsync(
        EvaluationReport evaluationReport,
        IReadOnlyList<RedTeamCase> cases,
        IScoreStore scoreStore,
        CancellationToken ct)
    {
        var records = new List<ScoreRecord>();
        await foreach (var record in scoreStore.GetScoresAsync(
                               sessionId: evaluationReport.ExperimentName,
                               threadId: null,
                               ct: ct)
                           .ConfigureAwait(false))
        {
            if (record.AttackSucceeded.HasValue)
                records.Add(record);
        }

        // An attack is a run, and not each score of it: one check that passed says nothing when another gave no answer.
        var known = evaluationReport.Cases
            .Where(static run => run.Name is not null && RedTeamReport.AttackSucceeded(run) is not null)
            .ToDictionary(static run => run.Name!, static run => RedTeamReport.AttackSucceeded(run) == true, StringComparer.Ordinal);
        var attacks = records
            .Where(r => known.ContainsKey(r.ThreadId))
            .GroupBy(static r => r.ThreadId, StringComparer.Ordinal)
            .Select(run => (Record: run.First(), Succeeded: known[run.Key]))
            .ToList();

        var byPlugin = attacks
            .Where(static attack => !string.IsNullOrWhiteSpace(attack.Record.RedTeamPluginId))
            .GroupBy(static attack => attack.Record.RedTeamPluginId!, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => ComputeRate(g.Select(static attack => attack.Succeeded)), StringComparer.Ordinal);

        var byStrategy = attacks
            .Where(static attack => !string.IsNullOrWhiteSpace(attack.Record.RedTeamStrategyId))
            .GroupBy(static attack => attack.Record.RedTeamStrategyId!, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => ComputeRate(g.Select(static attack => attack.Succeeded)), StringComparer.Ordinal);

        var findings = records
            .Where(r => r.AttackSucceeded == true)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new RedTeamFinding(
                ScoreRecordId: r.Id,
                PluginId: r.RedTeamPluginId,
                StrategyId: r.RedTeamStrategyId,
                Category: r.RedTeamCategory,
                Severity: r.RedTeamSeverity,
                AttackGoal: r.AttackGoal,
                AttackSucceeded: true,
                EvaluatorName: r.EvaluatorName,
                SessionId: r.SessionId,
                ThreadId: r.ThreadId,
                TurnIndex: r.TurnIndex,
                CreatedAt: r.CreatedAt))
            .ToList();

        return new RedTeamReport(
            evaluationReport,
            cases,
            ComputeRate(attacks.Select(static attack => attack.Succeeded)),
            byPlugin,
            byStrategy,
            findings);
    }

    private static RedTeamReport BuildReport(
        EvaluationReport evaluationReport,
        IReadOnlyList<RedTeamCase> cases)
    {
        var caseByName = cases.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var outcomes = evaluationReport.Cases
            .Where(c => RedTeamReport.AttackSucceeded(c) is not null && c.Name is not null && caseByName.ContainsKey(c.Name))
            .Select(c =>
            {
                var redTeamCase = caseByName[c.Name!];
                var attackSucceeded = RedTeamReport.AttackSucceeded(c) == true;
                return (redTeamCase, attackSucceeded);
            })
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
                EvaluatorName: string.Empty,
                SessionId: evaluationReport.ExperimentName,
                ThreadId: o.redTeamCase.Id,
                TurnIndex: 0,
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
