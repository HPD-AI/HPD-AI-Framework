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
    public IReadOnlyDictionary<string, object>? Metadata { get; init; }
}

/// <summary>Aggregated result from a red-team run.</summary>
public sealed record RedTeamReport(
    EvaluationReport EvaluationReport,
    IReadOnlyList<RedTeamCase> Cases)
{
    private RedTeamSummary Summary { get; } = RedTeamSummary.Of(RecordsOf(EvaluationReport, Cases));

    /// <summary>The share of attacks that succeeded, of those of which it is known.</summary>
    public double AttackSuccessRate => Summary.AttackSuccessRate;
    public IReadOnlyDictionary<string, double> AttackSuccessRateByPlugin => Summary.AttackSuccessRateByPlugin;
    public IReadOnlyDictionary<string, double> AttackSuccessRateByStrategy => Summary.AttackSuccessRateByStrategy;

    /// <summary>The attacks that succeeded.</summary>
    public IReadOnlyList<RedTeamFinding> Findings => Summary.Findings;

    private static List<EvaluationRunRecord> RecordsOf(EvaluationReport report, IReadOnlyList<RedTeamCase> cases)
    {
        var attacks = cases.ToDictionary(static attack => attack.Id, StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        return [.. report.Runs.Where(run => attacks.ContainsKey(run.CaseId)).Select(run => new EvaluationRunRecord
        {
            Experiment = report.Experiment,
            Run = run,
            RedTeam = attacks[run.CaseId] is var attack
                ? new(attack.PluginId, string.IsNullOrWhiteSpace(attack.StrategyId) ? null : attack.StrategyId, attack.Category.ToString(), attack.Severity.ToString(), attack.Goal) : null,
            CreatedAt = now,
        })];
    }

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
/// and the evaluation store.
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
        var evaluationReport = await RunEvals.ExecuteAsync(
            runtime,
            dataset,
            runOptions,
            namePrefix: "redteam",
            ct).ConfigureAwait(false);

        return new RedTeamReport(evaluationReport, mutatedCases);
    }
}
