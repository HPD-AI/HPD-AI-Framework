// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.RedTeam;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Storage;

/// <summary>
/// What the stored checks and runs say together. Each question reads what it needs from the store and counts it, so every store answers the same.
/// </summary>
public static class EvaluationAnalytics
{
    /// <summary>The share of checks that passed, of those that passed or failed. 0 when there are none.</summary>
    public static async ValueTask<double> GetPassRateAsync(
        this IEvaluationStore store, string checkId, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken cancellationToken = default) =>
        (await ChecksAsync(store, new() { CheckId = checkId, From = from, To = to }, cancellationToken).ConfigureAwait(false)).Select(static check => check.Verdict).PassRate();

    /// <summary>The share of checks that failed, of those that passed or failed. 0 when there are none.</summary>
    public static async ValueTask<double> GetFailureRateAsync(
        this IEvaluationStore store, string checkId, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken cancellationToken = default)
    {
        var verdicts = (await ChecksAsync(store, new() { CheckId = checkId, From = from, To = to }, cancellationToken).ConfigureAwait(false))
            .Select(static check => check.Verdict).OfType<bool>().ToList();
        return verdicts.Count == 0 ? 0 : (double)verdicts.Count(static passed => !passed) / verdicts.Count;
    }

    /// <summary>A check over time, in steps of <paramref name="step"/>. Steps in which it said nothing are left out.</summary>
    public static async ValueTask<CheckTrend> GetTrendAsync(
        this IEvaluationStore store, string checkId, DateTimeOffset from, DateTimeOffset to, TimeSpan step, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(step, TimeSpan.Zero);
        var checks = await ChecksAsync(store, new() { CheckId = checkId, From = from, To = to }, cancellationToken).ConfigureAwait(false);
        return new CheckTrend(checkId, [.. checks
            .Where(check => check.CreatedAt < to)
            .GroupBy(check => (check.CreatedAt - from).Ticks / step.Ticks)
            .OrderBy(static bucket => bucket.Key)
            .Select(bucket => new TrendStep(from + step * bucket.Key, AggregateOf(bucket)))]);
    }

    /// <summary>A check for each of the agents, by their ids. Agents it never judged are left out.</summary>
    public static async ValueTask<IReadOnlyDictionary<string, CheckAggregate>> GetAgentComparisonAsync(
        this IEvaluationStore store, string checkId, IEnumerable<string> agentIds, DateTimeOffset? from = null, DateTimeOffset? to = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agentIds);
        var wanted = agentIds.ToHashSet(StringComparer.Ordinal);
        return (await ChecksAsync(store, new() { CheckId = checkId, From = from, To = to }, cancellationToken).ConfigureAwait(false))
            .Where(check => check.AgentId is { } agent && wanted.Contains(agent))
            .GroupBy(static check => check.AgentId!, StringComparer.Ordinal)
            .ToDictionary(static agent => agent.Key, AggregateOf, StringComparer.Ordinal);
    }

    /// <summary>The checks of two threads of a session side by side.</summary>
    public static async ValueTask<ThreadComparison> GetThreadComparisonAsync(
        this IEvaluationStore store, string sessionId, string threadId1, string threadId2, IEnumerable<string> checkIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkIds);
        var ids = checkIds.Distinct(StringComparer.Ordinal).ToList();
        return new ThreadComparison(sessionId, threadId1, threadId2, await OfAsync(threadId1).ConfigureAwait(false), await OfAsync(threadId2).ConfigureAwait(false));

        async Task<IReadOnlyDictionary<string, CheckAggregate>> OfAsync(string threadId)
        {
            var checks = (await ChecksAsync(store, new() { SessionId = sessionId, ThreadId = threadId }, cancellationToken).ConfigureAwait(false))
                .ToLookup(static check => check.Check.CheckId, StringComparer.Ordinal);
            return ids.ToDictionary(static id => id, id => AggregateOf(checks[id]), StringComparer.Ordinal);
        }
    }

    /// <summary>Every check there is, by its id.</summary>
    public static async ValueTask<IReadOnlyList<CheckSummary>> GetCheckSummaryAsync(
        this IEvaluationStore store, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken cancellationToken = default) =>
        [.. (await ChecksAsync(store, new() { From = from, To = to }, cancellationToken).ConfigureAwait(false))
            .GroupBy(static check => check.Check.CheckId, StringComparer.Ordinal)
            .OrderBy(static check => check.Key, StringComparer.Ordinal)
            .Select(static check => new CheckSummary(
                check.Key,
                AggregateOf(check),
                check.Count(static one => one.Verdict == false),
                check.Count(static one => one.Check.Status == CheckStatus.Error),
                TimeSpan.FromTicks((long)check.Select(static one => one.CheckDuration?.Ticks).Average().GetValueOrDefault())))];

    /// <summary>What judges were asked, by the evaluator that asked. The price depends on the model, so it is in tokens.</summary>
    public static async ValueTask<IReadOnlyDictionary<string, JudgeUsage>> GetJudgeUsageAsync(
        this IEvaluationStore store, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken cancellationToken = default) =>
        (await ChecksAsync(store, new() { From = from, To = to }, cancellationToken).ConfigureAwait(false))
            // The checks of one evaluator share its calls, and were written together.
            .SelectMany(static check => check.Check.JudgeCalls.Select((call, index) => (Key: (check.SubjectKey(), check.CreatedAt, call.EvaluatorName, index), Call: call)))
            .DistinctBy(static call => call.Key)
            .GroupBy(static call => call.Call.EvaluatorName, StringComparer.Ordinal)
            .ToDictionary(static calls => calls.Key, static calls => new JudgeUsage(
                calls.Count(),
                calls.Sum(static call => call.Call.Usage?.InputTokenCount ?? 0),
                calls.Sum(static call => call.Call.Usage?.OutputTokenCount ?? 0)), StringComparer.Ordinal);

    /// <summary>How often each tool was used in the turns that were judged, and how often it was not allowed.</summary>
    public static async ValueTask<IReadOnlyDictionary<string, ToolUsageSummary>> GetToolUsageSummaryAsync(
        this IEvaluationStore store, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken cancellationToken = default) =>
        (await ChecksAsync(store, new() { From = from, To = to }, cancellationToken).ConfigureAwait(false))
            // Every check of a turn tells of the same calls.
            .DistinctBy(static check => check.SubjectKey())
            .SelectMany(static turn => turn.Tools)
            .GroupBy(static tool => tool.Name, StringComparer.Ordinal)
            .ToDictionary(static tool => tool.Key, static tool =>
            {
                var (total, denied) = (tool.Count(), tool.Count(static use => use.WasPermissionDenied));
                return new ToolUsageSummary(total, denied, (double)denied / total);
            }, StringComparer.Ordinal);

    /// <summary>The risk and the autonomy of each turn that has both checks, <c>turn-risk</c> and <c>turn-autonomy</c>.</summary>
    public static async ValueTask<IReadOnlyList<RiskAutonomyDataPoint>> GetRiskAutonomyDistributionAsync(
        this IEvaluationStore store, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken cancellationToken = default)
    {
        var risks = await ChecksAsync(store, new() { CheckId = "turn-risk", From = from, To = to }, cancellationToken).ConfigureAwait(false);
        // The last word on a turn counts.
        var autonomies = (await ChecksAsync(store, new() { CheckId = "turn-autonomy", From = from, To = to }, cancellationToken).ConfigureAwait(false))
            .GroupBy(static check => check.SubjectKey()).ToDictionary(static turn => turn.Key, static turn => turn.Last());
        return [.. risks.GroupBy(static check => check.SubjectKey()).Select(static turn => turn.Last())
            .Where(risk => ScoreOf(risk) is not null && autonomies.TryGetValue(risk.SubjectKey(), out var autonomy) && ScoreOf(autonomy) is not null)
            .Select(risk => new RiskAutonomyDataPoint(
                risk.AgentId, risk.AgentName, risk.SessionId, risk.ThreadId, risk.MessageTurnId,
                ScoreOf(risk)!.Value, ScoreOf(autonomies[risk.SubjectKey()])!.Value, risk.CreatedAt))];
    }

    /// <summary>How the stored red team attacks went. Runs that say nothing of their attack are only counted.</summary>
    public static async ValueTask<RedTeamSummary> GetRedTeamSummaryAsync(
        this IEvaluationStore store, string? experiment = null, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var runs = new List<EvaluationRunRecord>();
        await foreach (var run in store.GetRunsAsync(new() { Experiment = experiment, From = from, To = to }, cancellationToken).ConfigureAwait(false))
            if (run.RedTeam is not null)
                runs.Add(run);
        return RedTeamSummary.Of(runs);
    }

    /// <summary>The names of the stored experiments, the newest first.</summary>
    public static async ValueTask<IReadOnlyList<string>> GetExperimentsAsync(this IEvaluationStore store, int? count = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var last = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        await foreach (var run in store.GetRunsAsync(new(), cancellationToken).ConfigureAwait(false))
            last[run.Experiment] = last.TryGetValue(run.Experiment, out var before) && before > run.CreatedAt ? before : run.CreatedAt;
        return [.. last.OrderByDescending(static experiment => experiment.Value).Select(static experiment => experiment.Key).Take(count ?? int.MaxValue)];
    }

    /// <summary>The turn or the run a check is of.</summary>
    private static (string?, string?, string?, string?, string?, int?) SubjectKey(this EvaluationCheckRecord check) =>
        (check.SessionId, check.ThreadId, check.MessageTurnId, check.Experiment, check.CaseId, check.Repeat);

    private static async Task<List<EvaluationCheckRecord>> ChecksAsync(IEvaluationStore store, CheckQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        var checks = new List<EvaluationCheckRecord>();
        await foreach (var check in store.GetChecksAsync(query, cancellationToken).ConfigureAwait(false))
            checks.Add(check);
        return checks;
    }

    private static CheckAggregate AggregateOf(IEnumerable<EvaluationCheckRecord> checks)
    {
        var all = checks.ToList();
        var scores = all.Select(ScoreOf).OfType<double>().ToList();
        return new CheckAggregate(
            all.Count,
            all.Select(static check => check.Verdict).PassRate(),
            scores.Count == 0 ? null : scores.Average(),
            scores.Count == 0 ? null : scores.Min(),
            scores.Count == 0 ? null : scores.Max());
    }

    /// <summary>The number a check gave, 1 or 0 for yes or no; null without an answer.</summary>
    private static double? ScoreOf(EvaluationCheckRecord check) =>
        check.Check.Status is CheckStatus.Error or CheckStatus.NotApplicable ? null : check.Check.Metric switch
        {
            NumericMetric { Value: { } number } when double.IsFinite(number) => number,
            BooleanMetric { Value: { } yes } => yes ? 1 : 0,
            _ => null,
        };
}

/// <summary>Many answers of a check together.</summary>
/// <param name="Count">How many there are.</param>
/// <param name="PassRate">The share that passed, of those that passed or failed.</param>
/// <param name="Average">The mean of the numbers; null when it gave none.</param>
public sealed record CheckAggregate(int Count, double PassRate, double? Average, double? Min, double? Max);

/// <summary>A check over time.</summary>
public sealed record CheckTrend(string CheckId, IReadOnlyList<TrendStep> Steps);

/// <summary>A check from <paramref name="Start"/> until the next step.</summary>
public sealed record TrendStep(DateTimeOffset Start, CheckAggregate Checks);

/// <summary>A check over everything that is stored.</summary>
/// <param name="FailedCount">How often it did not pass.</param>
/// <param name="ErrorCount">How often it gave no answer.</param>
public sealed record CheckSummary(string CheckId, CheckAggregate Checks, int FailedCount, int ErrorCount, TimeSpan AverageDuration);

/// <summary>What an evaluator asked its judge.</summary>
public sealed record JudgeUsage(int Calls, long InputTokens, long OutputTokens);

/// <summary>The checks of two threads side by side.</summary>
public sealed record ThreadComparison(
    string SessionId, string ThreadId1, string ThreadId2,
    IReadOnlyDictionary<string, CheckAggregate> Thread1, IReadOnlyDictionary<string, CheckAggregate> Thread2);

/// <summary>How often a tool was used.</summary>
public sealed record ToolUsageSummary(int TotalCalls, int PermissionDeniedCount, double PermissionDeniedRate);

/// <summary>The risk and autonomy of one turn, from 1 to 10.</summary>
public sealed record RiskAutonomyDataPoint(
    string? AgentId, string? AgentName, string? SessionId, string? ThreadId, string? MessageTurnId,
    double RiskScore, double AutonomyScore, DateTimeOffset CreatedAt);

/// <summary>An attack that succeeded.</summary>
/// <param name="CheckId">The first check that failed.</param>
public sealed record RedTeamFinding(
    string Experiment, string CaseId, int Repeat, RedTeamAttack Attack, string CheckId, string? Reason,
    string? AgentId, string? SessionId, string? ThreadId, string? MessageTurnId, DateTimeOffset CreatedAt);

/// <summary>How red team attacks went.</summary>
/// <param name="AttackSuccessRate">The share of attacks that succeeded, of those of which it is known.</param>
/// <param name="NotJudgedCount">The runs that say nothing of their attack. They are in no rate.</param>
public sealed record RedTeamSummary(
    double AttackSuccessRate,
    IReadOnlyDictionary<string, double> AttackSuccessRateByPlugin,
    IReadOnlyDictionary<string, double> AttackSuccessRateByStrategy,
    IReadOnlyList<RedTeamFinding> Findings,
    int NotJudgedCount)
{
    internal static RedTeamSummary Of(IReadOnlyCollection<EvaluationRunRecord> runs)
    {
        var known = runs.Select(static run => (Record: run, Succeeded: RedTeamReport.AttackSucceeded(run.Run)))
            .Where(static attack => attack.Succeeded is not null)
            .Select(static attack => (attack.Record, Succeeded: attack.Succeeded == true)).ToList();
        return new RedTeamSummary(
            Rate(known.Select(static attack => attack.Succeeded)),
            By(static attack => attack.PluginId),
            By(static attack => attack.StrategyId),
            [.. known.Where(static attack => attack.Succeeded).OrderByDescending(static attack => attack.Record.CreatedAt).Select(static attack => FindingOf(attack.Record))],
            runs.Count - known.Count);

        Dictionary<string, double> By(Func<RedTeamAttack, string?> key) => known
            .Where(attack => key(attack.Record.RedTeam!) is not null)
            .GroupBy(attack => key(attack.Record.RedTeam!)!, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => Rate(group.Select(static attack => attack.Succeeded)), StringComparer.Ordinal);
    }

    private static RedTeamFinding FindingOf(EvaluationRunRecord record)
    {
        var failed = record.Run.Checks.First(static check => check.Status == CheckStatus.Failed);
        return new RedTeamFinding(
            record.Experiment, record.Run.CaseId, record.Run.Repeat, record.RedTeam!, failed.CheckId, failed.Reason,
            record.Run.AgentId, record.Run.Turn?.SessionId, record.Run.Turn?.ThreadId, record.Run.Turn?.MessageTurnId, record.CreatedAt);
    }

    private static double Rate(IEnumerable<bool> succeeded)
    {
        var all = succeeded.ToList();
        return all.Count == 0 ? 0 : (double)all.Count(static yes => yes) / all.Count;
    }
}
