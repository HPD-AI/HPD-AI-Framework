// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI.Evaluation;
using HPD.Agent.Evaluations.Storage;

namespace HPD.Agent.Evaluations.Batch;

// ── IReportEvaluator ─────────────────────────────────────────────────────────

/// <summary>
/// Report-level evaluator run once after all cases complete.
/// Receives the full EvaluationReport and returns analysis results.
/// </summary>
public interface IReportEvaluator
{
    IReadOnlyList<ReportAnalysis> Evaluate(EvaluationReport report);
}

/// <summary>Result of a report-level evaluator analysis.</summary>
public sealed record ReportAnalysis(
    string AnalyzerName,
    bool Passed,
    string Message,
    IDictionary<string, object>? Details = null);

public sealed record ConfusionMatrix(
    int TruePositive,
    int FalsePositive,
    int TrueNegative,
    int FalseNegative)
{
    public int Total => TruePositive + FalsePositive + TrueNegative + FalseNegative;
    public double Accuracy => Total == 0 ? 0.0 : (double)(TruePositive + TrueNegative) / Total;
    public double Precision => TruePositive + FalsePositive == 0 ? 0.0 : (double)TruePositive / (TruePositive + FalsePositive);
    public double Recall => TruePositive + FalseNegative == 0 ? 0.0 : (double)TruePositive / (TruePositive + FalseNegative);
    public double F1 => Precision + Recall == 0.0 ? 0.0 : 2.0 * Precision * Recall / (Precision + Recall);
}

public sealed record PrecisionRecallPoint(double Threshold, double Precision, double Recall);

// ── EvaluationReport ─────────────────────────────────────────────────────────

/// <summary>What a batch found, or the scoring of a thread: every run, and what follows from them.</summary>
public sealed class EvaluationReport
{
    private const string NothingChecked = "nothing was checked: no check passed or failed";

    public string Experiment { get; }

    /// <summary>Every run, in the order of the dataset, those that were not tested included.</summary>
    public IReadOnlyList<CaseRun> Runs { get; }

    /// <summary>What the dataset's report evaluators found.</summary>
    public IReadOnlyList<ReportAnalysis> Analyses { get; internal set; }

    /// <summary>The share of runs, from 0 to 1, that may be lost to the infrastructure before <see cref="ThrowIfFailed"/> throws.</summary>
    public double AllowedInfrastructureErrors { get; init; }

    public EvaluationReport(string experiment, IReadOnlyList<CaseRun> runs, IReadOnlyList<ReportAnalysis>? analyses = null)
    {
        Experiment = experiment;
        Runs = runs;
        Analyses = analyses ?? [];
    }

    // ── Aggregate queries ─────────────────────────────────────────────────────

    /// <summary>
    /// The share of runs that were not tested because of the infrastructure (provider overloaded, environment not started). Treat pass rates as
    /// unreliable when this exceeds ~2%.
    /// </summary>
    public double InfrastructureErrorRate =>
        Runs.Count == 0 ? 0 : (double)Runs.Count(static run => run.Outcome == RunOutcome.InfrastructureError) / Runs.Count;

    /// <summary>
    /// The share of runs in which the check passed, of those where it passed or failed and those where the agent failed before. Where it had
    /// nothing to judge, gave no answer, or only measures, it is in no rate, and neither is a run that was not tested.
    /// </summary>
    public double PassRate(string checkId) => Verdicts(checkId).PassRate();

    private IEnumerable<bool?> Verdicts(string checkId) => Checks(checkId).Select(static check => check.Status switch
    {
        CheckStatus.Passed => true,
        CheckStatus.Failed or CheckStatus.NotRun => false,
        _ => (bool?)null,
    });

    /// <summary>What the check said in the runs that say something of the agent.</summary>
    private IEnumerable<CheckResult> Checks(string checkId) =>
        Runs.Where(static run => run.Counts).SelectMany(static run => run.Checks).Where(check => check.CheckId == checkId);

    private List<double> Scores(string checkId) =>
        [.. Checks(checkId).Select(static check => (check.Metric as NumericMetric)?.Value).OfType<double>()];

    /// <summary>The mean of what the check measured.</summary>
    public double AverageScore(string checkId) => Scores(checkId) is { Count: > 0 } scores ? scores.Average() : 0;

    /// <summary>What the check said in all runs together.</summary>
    public CheckAggregate GetAggregate(string checkId)
    {
        var scores = Scores(checkId);
        return new CheckAggregate(Checks(checkId).Count(), PassRate(checkId),
            scores.Count == 0 ? null : scores.Average(), scores.Count == 0 ? null : scores.Min(), scores.Count == 0 ? null : scores.Max());
    }

    // ── The gate ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Throws, with every reason, when a run failed or was not tested, a check that must always pass did not, a report evaluator did not pass,
    /// or nothing was checked. For CI and releases; a batch that is only there to measure does not call it.
    /// </summary>
    /// <remarks><see cref="RunEvalsOptions.AllowedInfrastructureErrors"/> says how many runs may be lost to the infrastructure.</remarks>
    public void ThrowIfFailed()
    {
        if (FailureReasons is { Count: > 0 } reasons)
            throw new InvalidOperationException(string.Join("\n", reasons));
    }

    /// <summary>Why <see cref="ThrowIfFailed"/> throws; empty when it does not.</summary>
    public IReadOnlyList<string> FailureReasons
    {
        get
        {
            List<string> reasons = [.. FailedRuns(), .. FailedChecks(), .. SilentChecks(),
                .. Analyses.Where(static analysis => !analysis.Passed).Select(static analysis => $"{analysis.AnalyzerName}: {OneLine(analysis.Message)}")];
            if (reasons.Count == 0 && !Runs.Where(static run => run.Counts).SelectMany(static run => run.Checks)
                    .Any(static check => check.Status is CheckStatus.Passed or CheckStatus.Failed))
                reasons.Add(NothingChecked);
            return reasons;
        }
    }

    private IEnumerable<string> FailedRuns()
    {
        var unavailable = Runs.Where(static run => run.Outcome == RunOutcome.InfrastructureError).ToList();
        var untested = Runs.Where(static run => run.Outcome == RunOutcome.ConfigurationError).ToList();
        if (unavailable.Count > 0 && (unavailable.Count == Runs.Count || InfrastructureErrorRate > AllowedInfrastructureErrors))
            untested.AddRange(unavailable);

        if (untested.Count > 0)
            yield return $"{untested.Count} of {Runs.Count} runs were not tested: {Summarize(untested)}";
        if (Runs.Where(static run => run.Outcome == RunOutcome.EnvironmentLost).ToList() is { Count: > 0 } lost)
            yield return $"{lost.Count} of {Runs.Count} runs lost their environment: {Summarize(lost)}";
        if (Runs.Where(static run => run.Outcome == RunOutcome.AgentFailed).ToList() is { Count: > 0 } failed)
            yield return $"the agent failed in {failed.Count} of {Runs.Count} runs: {Summarize(failed)}";
    }

    private IEnumerable<string> FailedChecks()
    {
        var failed = new List<(string Check, string? Reason)>();
        foreach (var run in Runs.Where(static run => run.Outcome == RunOutcome.Judged))
        foreach (var evaluator in Required(run).GroupBy(static check => (object?)check.From?.Evaluator ?? check, ReferenceEqualityComparer.Instance))
        {
            // As in live evaluation each metric counts, such as what an oracle says of the agent's claim.
            string? told = null;
            foreach (var (name, reason) in EvaluationStatusExtensions.Violations(evaluator.Select(static check => (check.CheckId, check.Status, check.Reason))))
            {
                // One that only repeats why another failed says nothing new.
                if (told is null || reason != told)
                    failed.Add((name, reason));
                told ??= reason;
            }
        }

        foreach (var check in failed.GroupBy(static entry => entry.Check).OrderBy(static check => check.Key, StringComparer.Ordinal))
            yield return $"'{check.Key}' did not pass in {check.Count()} of {Checks(check.Key).Count()} runs" +
                (check.First().Reason is { } reason ? $": {OneLine(reason)}" : "");
    }

    /// <summary>Checks that must pass and that no run got an answer from, without a run that failed to explain it.</summary>
    private IEnumerable<string> SilentChecks() => Runs
        .SelectMany(static run => Required(run).Where(static check => check.From is null || check.From.Main == check.CheckId).Select(check => (Run: run, Check: check)))
        .GroupBy(static entry => (entry.Check.CheckId, Origin: entry.Check.From?.Origin), SameOrigin)
        .Where(static check => check.All(static entry =>
            entry.Run.Outcome is RunOutcome.Judged or RunOutcome.InfrastructureError && entry.Run.Checks
                // Any metric of its evaluator is an answer, whichever comes first.
                .Where(other => ReferenceEquals(other, entry.Check) || entry.Check.From is { } from && ReferenceEquals(other.From?.Evaluator, from.Evaluator))
                .All(static check => check.Status is CheckStatus.NotRun or CheckStatus.NotApplicable)))
        .Select(static check => check.Key.CheckId).Distinct().Select(static check => $"'{check}' judged no run");

    private static readonly IEqualityComparer<(string CheckId, object? Origin)> SameOrigin = EqualityComparer<(string CheckId, object? Origin)>.Create(
        static (one, other) => one.CheckId == other.CheckId && ReferenceEquals(one.Origin, other.Origin), static key => key.CheckId.GetHashCode(StringComparison.Ordinal));

    private static IEnumerable<CheckResult> Required(CaseRun run) => run.Checks.Where(static check => check.Policy == EvalPolicy.MustAlwaysPass);

    /// <summary>How often each code occurred, with the message of the first.</summary>
    private static string Summarize(IEnumerable<CaseRun> runs) => string.Join("; ", runs
        .Select(static run => run.Problem ?? new RunProblem(run.Outcome.ToString(), ""))
        .GroupBy(static problem => problem.Code, StringComparer.Ordinal)
        .OrderByDescending(static group => group.Count()).ThenBy(static group => group.Key, StringComparer.Ordinal)
        .Select(static group => $"{group.Count()} {group.Key} ({OneLine(group.First().Message)})"));

    private static string OneLine(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 200 ? line : line[..200] + "…";
    }

    internal static string FormatPercent(double value) =>
        (value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string FormatPercentDelta(double value) =>
        (value * 100).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + "%";

    // ── Rendering ─────────────────────────────────────────────────────────────

    private List<string> CheckIds => [.. Runs.SelectMany(static run => run.Checks).Select(static check => check.CheckId).Distinct().Order(StringComparer.Ordinal)];

    private bool SaysWhatPassed(string checkId) => Verdicts(checkId).Any(static verdict => verdict is not null);

    public void Print(EvaluationReport? baseline = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== {Experiment} ===");

        foreach (var id in CheckIds.Where(id => Checks(id).Any()))
        {
            var rate = PassRate(id);
            var scores = Scores(id);
            var delta = baseline is null ? "" : $" (Δ{FormatPercentDelta(rate - baseline.PassRate(id))})";
            sb.AppendLine($"  {id}:{(SaysWhatPassed(id) ? $" pass={FormatPercent(rate)}{delta} " : "")}" +
                          (scores.Count > 0 ? string.Create(CultureInfo.InvariantCulture, $" avg={scores.Average():F3}") : ""));
        }

        foreach (var ended in Runs.Where(static run => run.Outcome != RunOutcome.Judged).GroupBy(static run => run.Outcome))
            sb.AppendLine($"  {ended.Key}: {ended.Count()} of {Runs.Count} runs: {Summarize(ended)}");
        foreach (var run in Runs.Where(static run => run.CleanupProblem is not null))
            sb.AppendLine($"  {run.CaseId}: cleanup failed: {OneLine(run.CleanupProblem!)}");

        foreach (var reason in FailureReasons.Where(static reason => reason != NothingChecked))
            sb.AppendLine($"FAILED: {reason}");

        Console.Write(sb);
    }

    public string ToJson() => new JsonObject
    {
        ["experiment"] = Experiment,
        ["infrastructureErrorRate"] = InfrastructureErrorRate,
        ["failureReasons"] = new JsonArray([.. FailureReasons.Select(static reason => (JsonNode)reason)]),
        ["runs"] = new JsonArray([.. Runs.Select(static run => (JsonNode)new JsonObject
        {
            ["caseId"] = run.CaseId,
            ["repeat"] = run.Repeat,
            ["attempts"] = run.Attempts,
            ["agentId"] = run.AgentId,
            ["outcome"] = run.Outcome.ToString(),
            ["problem"] = run.Problem is { } problem ? new JsonObject { ["code"] = problem.Code, ["message"] = problem.Message } : null,
            ["providerKey"] = run.Turn?.ProviderKey,
            ["modelId"] = run.Turn?.ModelId,
            ["responseModelId"] = run.Turn?.ResponseModelId,
            ["seconds"] = run.Turn?.Duration.TotalSeconds,
            ["checks"] = new JsonArray([.. run.Checks.Select(static check => (JsonNode)new JsonObject
            {
                ["id"] = check.CheckId,
                ["version"] = check.Version,
                ["policy"] = check.Policy.ToString(),
                ["status"] = check.Status.ToString(),
                ["value"] = check.Metric switch
                {
                    NumericMetric { Value: { } number } when double.IsFinite(number) => JsonValue.Create(number),
                    BooleanMetric { Value: { } yes } => JsonValue.Create(yes),
                    StringMetric { Value: { } text } => JsonValue.Create(text),
                    _ => null,
                },
                ["reason"] = check.Reason,
            })]),
            ["cleanupProblem"] = run.CleanupProblem,
            ["callbackProblem"] = run.CallbackProblem,
        })]),
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Writes the report to <paramref name="outputPath"/> as one HTML file that needs nothing else.</summary>
    public async Task WriteHtmlAsync(string outputPath)
    {
        var ids = CheckIds;
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\"><head><meta charset=\"UTF-8\">");
        sb.AppendLine("<title>Evaluation Report</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{font-family:system-ui,sans-serif;margin:2rem;color:#222}");
        sb.AppendLine("h1{font-size:1.5rem;margin-bottom:.5rem}");
        sb.AppendLine("h2{font-size:1.1rem;margin-top:2rem;margin-bottom:.5rem;color:#444}");
        sb.AppendLine("table{border-collapse:collapse;width:100%;margin-bottom:1.5rem}");
        sb.AppendLine("th,td{border:1px solid #ddd;padding:.4rem .7rem;text-align:left;font-size:.9rem}");
        sb.AppendLine("th{background:#f4f4f4;font-weight:600}");
        sb.AppendLine(".pass{color:#1a7a1a;font-weight:600}.fail{color:#c0392b;font-weight:600}");
        sb.AppendLine(".warn{color:#b8720a;font-weight:600}");
        sb.AppendLine(".tag{display:inline-block;padding:.15rem .4rem;border-radius:.25rem;font-size:.8rem}");
        sb.AppendLine(".tag-pass{background:#d4edda;color:#1a7a1a}.tag-fail{background:#f8d7da;color:#c0392b}.tag-none{background:#eee;color:#555}");
        sb.AppendLine("</style></head><body>");

        sb.AppendLine($"<h1>Evaluation Report: {HtmlEncode(Experiment)}</h1>");
        sb.AppendLine($"<p>Generated: {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC &nbsp;|&nbsp; " +
                      $"Runs: {Runs.Count} &nbsp;|&nbsp; Not tested: {Runs.Count(static run => !run.Counts)}</p>");

        if (FailureReasons.Where(static reason => reason != NothingChecked).ToList() is { Count: > 0 } reasons)
        {
            sb.AppendLine("<div style=\"background:#fdf3cd;border:1px solid #f0c040;padding:.75rem 1rem;border-radius:.3rem;margin-bottom:1rem\">");
            sb.AppendLine("<strong class=\"warn\">&#9888; Failed</strong><br>");
            foreach (var reason in reasons)
                sb.AppendLine($"<code>{HtmlEncode(reason)}</code><br>");
            sb.AppendLine("</div>");
        }

        if (InfrastructureErrorRate > 0.02)
        {
            sb.AppendLine("<div style=\"background:#fff3cd;border:1px solid #ffc107;padding:.5rem .75rem;border-radius:.3rem;margin-bottom:1rem\">");
            sb.AppendLine($"<strong class=\"warn\">&#9888; Infrastructure error rate: {FormatPercent(InfrastructureErrorRate)}</strong> — " +
                          "results may be unreliable; consider re-running affected cases.</div>");
        }

        if (ids.Count > 0)
        {
            sb.AppendLine("<h2>Checks</h2>");
            sb.AppendLine("<table><thead><tr><th>Check</th><th>Pass Rate</th><th>Avg Score</th></tr></thead><tbody>");
            foreach (var id in ids)
            {
                var rate = PassRate(id);
                var cls = rate >= 1.0 ? "pass" : rate >= 0.8 ? "" : "fail";
                var scores = Scores(id);
                sb.AppendLine($"<tr><td>{HtmlEncode(id)}</td>" +
                              (SaysWhatPassed(id) ? $"<td class=\"{cls}\">{FormatPercent(rate)}</td>" : "<td>—</td>") +
                              $"<td>{(scores.Count > 0 ? scores.Average().ToString("F3", CultureInfo.InvariantCulture) : "—")}</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        if (Runs.Count > 0)
        {
            sb.AppendLine("<h2>Runs</h2>");
            sb.AppendLine("<table><thead><tr><th>Case</th><th>Repeat</th><th>Attempts</th><th>Outcome</th><th>Provider</th><th>Model</th><th>Response Model</th>");
            foreach (var id in ids)
                sb.AppendLine($"<th>{HtmlEncode(id)}</th>");
            sb.AppendLine("<th>Turn ms</th></tr></thead><tbody>");

            foreach (var run in Runs)
            {
                sb.AppendLine($"<tr><td>{HtmlEncode(run.CaseId)}</td><td>{run.Repeat}</td><td>{run.Attempts}</td>");
                sb.AppendLine($"<td>{HtmlEncode(run.Problem is { } problem ? $"{run.Outcome}: {problem.Code}: {problem.Message}" : run.Outcome.ToString())}</td>");
                sb.AppendLine($"<td>{HtmlEncode(run.Turn?.ProviderKey ?? "")}</td>");
                sb.AppendLine($"<td>{HtmlEncode(run.Turn?.ModelId ?? "")}</td>");
                sb.AppendLine($"<td>{HtmlEncode(run.Turn?.ResponseModelId ?? "")}</td>");
                foreach (var id in ids)
                {
                    sb.AppendLine(run.Checks.FirstOrDefault(check => check.CheckId == id) is { } check
                        ? $"<td><span class=\"tag tag-{ClassOf(check.Status)}\" title=\"{HtmlEncode(check.Reason ?? "")}\">{HtmlEncode(Display(check))}</span></td>"
                        : "<td>—</td>");
                }
                sb.AppendLine($"<td>{run.Turn?.Duration.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture) ?? "—"}</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        sb.AppendLine("</body></html>");

        await File.WriteAllTextAsync(outputPath, sb.ToString()).ConfigureAwait(false);
    }

    private static string HtmlEncode(string text)
        => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string ClassOf(CheckStatus status) => status switch
    {
        CheckStatus.Passed => "pass",
        CheckStatus.Failed or CheckStatus.Error => "fail",
        _ => "none",
    };

    private static string Display(CheckResult check) => check switch
    {
        { Status: CheckStatus.Passed or CheckStatus.Failed or CheckStatus.Measured, Metric: NumericMetric { Value: { } number } } => number.ToString("F2", CultureInfo.InvariantCulture),
        { Status: CheckStatus.Passed } => "✓",
        { Status: CheckStatus.Failed } => "✗",
        { Status: CheckStatus.Measured, Metric: StringMetric { Value: { } text } } => text,
        _ => check.Status.ToString(),
    };
}

// ── Built-in report evaluators ────────────────────────────────────────────────

/// <summary>Fails the report if the named evaluator's pass rate is below the threshold.</summary>
public sealed class PassRateThresholdAnalyzer : IReportEvaluator
{
    private readonly string _evaluatorName;
    private readonly double _threshold;

    public PassRateThresholdAnalyzer(string evaluatorName, double threshold)
    {
        _evaluatorName = evaluatorName;
        _threshold = threshold;
    }

    public IReadOnlyList<ReportAnalysis> Evaluate(EvaluationReport report)
    {
        var rate = report.PassRate(_evaluatorName);
        return [new ReportAnalysis(
            GetType().Name,
            rate >= _threshold,
            $"'{_evaluatorName}' pass rate {EvaluationReport.FormatPercent(rate)} {(rate >= _threshold ? ">=" : "<")} threshold {EvaluationReport.FormatPercent(_threshold)}")];
    }
}

/// <summary>Fails the report if the named evaluator's average score is below the threshold.</summary>
public sealed class AverageScoreThresholdAnalyzer : IReportEvaluator
{
    private readonly string _evaluatorName;
    private readonly double _threshold;

    public AverageScoreThresholdAnalyzer(string evaluatorName, double threshold)
    {
        _evaluatorName = evaluatorName;
        _threshold = threshold;
    }

    public IReadOnlyList<ReportAnalysis> Evaluate(EvaluationReport report)
    {
        var avg = report.AverageScore(_evaluatorName);
        return [new ReportAnalysis(
            GetType().Name,
            avg >= _threshold,
            $"'{_evaluatorName}' average score {avg:F3} {(avg >= _threshold ? ">=" : "<")} threshold {_threshold:F3}")];
    }
}

/// <summary>Fails the report if the average score dropped by more than maxDelta vs baseline.</summary>
public sealed class ScoreRegressionAnalyzer : IReportEvaluator
{
    private readonly EvaluationReport _baseline;
    private readonly string _evaluatorName;
    private readonly double _maxDelta;

    public ScoreRegressionAnalyzer(EvaluationReport baseline, string evaluatorName, double maxDelta)
    {
        _baseline = baseline;
        _evaluatorName = evaluatorName;
        _maxDelta = maxDelta;
    }

    public IReadOnlyList<ReportAnalysis> Evaluate(EvaluationReport report)
    {
        var current = report.AverageScore(_evaluatorName);
        var baseline = _baseline.AverageScore(_evaluatorName);
        var delta = current - baseline;
        bool passed = delta >= -_maxDelta;
        return [new ReportAnalysis(
            GetType().Name,
            passed,
            $"'{_evaluatorName}' score delta {delta:+0.000;-0.000} (max allowed drop: {_maxDelta:F3})")];
    }
}

/// <summary>
/// Builds a binary confusion matrix by comparing a predicted metric to an expected metric.
/// Boolean metrics are used directly; numeric metrics are thresholded; string metrics match
/// <c>positiveLabel</c> case-insensitively.
/// </summary>
public sealed class ConfusionMatrixAnalyzer : IReportEvaluator
{
    private readonly string _predictedMetricName;
    private readonly string _expectedMetricName;
    private readonly double _threshold;
    private readonly string _positiveLabel;

    public ConfusionMatrixAnalyzer(
        string predictedMetricName,
        string expectedMetricName,
        double threshold = 0.5,
        string positiveLabel = "true")
    {
        _predictedMetricName = predictedMetricName;
        _expectedMetricName = expectedMetricName;
        _threshold = threshold;
        _positiveLabel = positiveLabel;
    }

    public IReadOnlyList<ReportAnalysis> Evaluate(EvaluationReport report)
    {
        int truePositive = 0;
        int falsePositive = 0;
        int trueNegative = 0;
        int falseNegative = 0;
        int skipped = 0;

        foreach (var run in report.Runs)
        {
            if (!TryReadBinaryMetric(run, _predictedMetricName, _threshold, _positiveLabel, out bool predicted) ||
                !TryReadBinaryMetric(run, _expectedMetricName, _threshold, _positiveLabel, out bool expected))
            {
                skipped++;
                continue;
            }

            if (predicted && expected) truePositive++;
            else if (predicted) falsePositive++;
            else if (expected) falseNegative++;
            else trueNegative++;
        }

        var matrix = new ConfusionMatrix(truePositive, falsePositive, trueNegative, falseNegative);
        var details = new Dictionary<string, object>
        {
            ["true_positive"] = matrix.TruePositive,
            ["false_positive"] = matrix.FalsePositive,
            ["true_negative"] = matrix.TrueNegative,
            ["false_negative"] = matrix.FalseNegative,
            ["total"] = matrix.Total,
            ["skipped"] = skipped,
            ["accuracy"] = matrix.Accuracy,
            ["precision"] = matrix.Precision,
            ["recall"] = matrix.Recall,
            ["f1"] = matrix.F1,
        };

        return [new ReportAnalysis(
            GetType().Name,
            matrix.Total > 0,
            $"'{_predictedMetricName}' vs '{_expectedMetricName}': " +
            $"TP={matrix.TruePositive}, FP={matrix.FalsePositive}, " +
            $"TN={matrix.TrueNegative}, FN={matrix.FalseNegative}, " +
            $"precision={matrix.Precision:F3}, recall={matrix.Recall:F3}, f1={matrix.F1:F3}",
            details)];
    }

    internal static bool TryReadBinaryMetric(
        CaseRun run,
        string metricName,
        double threshold,
        string positiveLabel,
        out bool value)
    {
        value = false;
        if (run.Checks.FirstOrDefault(check => check.CheckId == metricName)?.Metric is not { } metric)
            return false;

        switch (metric)
        {
            case BooleanMetric bm when bm.Value.HasValue:
                value = bm.Value.Value;
                return true;

            case NumericMetric nm when nm.Value.HasValue:
                value = nm.Value.Value >= threshold;
                return true;

            case StringMetric sm when sm.Value is not null:
                value = string.Equals(sm.Value, positiveLabel, StringComparison.OrdinalIgnoreCase);
                return true;

            default:
                return false;
        }
    }
}

/// <summary>
/// Computes precision/recall points and area under the precision-recall curve for
/// a numeric score metric against a binary expected metric.
/// </summary>
public sealed class PrecisionRecallAnalyzer : IReportEvaluator
{
    private readonly string _scoreMetricName;
    private readonly string _expectedMetricName;
    private readonly string _positiveLabel;

    public PrecisionRecallAnalyzer(
        string scoreMetricName,
        string expectedMetricName,
        string positiveLabel = "true")
    {
        _scoreMetricName = scoreMetricName;
        _expectedMetricName = expectedMetricName;
        _positiveLabel = positiveLabel;
    }

    public IReadOnlyList<ReportAnalysis> Evaluate(EvaluationReport report)
    {
        var observations = new List<(double Score, bool Expected)>();
        int skipped = 0;

        foreach (var run in report.Runs)
        {
            if (!TryReadScore(run, _scoreMetricName, out var score) ||
                !ConfusionMatrixAnalyzer.TryReadBinaryMetric(
                    run,
                    _expectedMetricName,
                    threshold: 0.5,
                    positiveLabel: _positiveLabel,
                    out bool expected))
            {
                skipped++;
                continue;
            }

            observations.Add((score, expected));
        }

        var points = BuildPoints(observations);
        var auc = ComputeAreaUnderCurve(points, observations);
        var details = new Dictionary<string, object>
        {
            ["auc"] = auc,
            ["points"] = points,
            ["total"] = observations.Count,
            ["skipped"] = skipped,
        };

        return [new ReportAnalysis(
            GetType().Name,
            observations.Count > 0,
            $"'{_scoreMetricName}' precision-recall AUC = {auc:F3} over {observations.Count} cases",
            details)];
    }

    private static bool TryReadScore(CaseRun run, string metricName, out double score)
    {
        score = 0.0;
        if (run.Checks.FirstOrDefault(check => check.CheckId == metricName)?.Metric is not { } metric)
            return false;

        switch (metric)
        {
            case NumericMetric nm when nm.Value.HasValue:
                score = nm.Value.Value;
                return true;

            case BooleanMetric bm when bm.Value.HasValue:
                score = bm.Value.Value ? 1.0 : 0.0;
                return true;

            default:
                return false;
        }
    }

    private static IReadOnlyList<PrecisionRecallPoint> BuildPoints(
        IReadOnlyList<(double Score, bool Expected)> observations)
    {
        if (observations.Count == 0)
            return [];

        int totalPositive = observations.Count(o => o.Expected);
        if (totalPositive == 0)
            return [new PrecisionRecallPoint(double.PositiveInfinity, 0.0, 0.0)];

        var points = new List<PrecisionRecallPoint>
        {
            new(double.PositiveInfinity, 1.0, 0.0),
        };

        foreach (var threshold in observations.Select(o => o.Score).Distinct().OrderByDescending(s => s))
        {
            var predicted = observations.Where(o => o.Score >= threshold).ToList();
            int truePositive = predicted.Count(o => o.Expected);
            int falsePositive = predicted.Count - truePositive;
            double precision = truePositive + falsePositive == 0
                ? 1.0
                : (double)truePositive / (truePositive + falsePositive);
            double recall = (double)truePositive / totalPositive;
            points.Add(new PrecisionRecallPoint(threshold, precision, recall));
        }

        return points;
    }

    private static double ComputeAreaUnderCurve(
        IReadOnlyList<PrecisionRecallPoint> points,
        IReadOnlyList<(double Score, bool Expected)> observations)
    {
        if (points.Count == 0 || observations.Count == 0)
            return 0.0;

        if (observations.Select(o => o.Score).Distinct().Count() <= 1)
            return (double)observations.Count(o => o.Expected) / observations.Count;

        double auc = 0.0;
        var ordered = points.OrderBy(p => p.Recall).ThenByDescending(p => p.Precision).ToList();
        for (int i = 1; i < ordered.Count; i++)
        {
            double deltaRecall = ordered[i].Recall - ordered[i - 1].Recall;
            if (deltaRecall <= 0)
                continue;

            auc += deltaRecall * ((ordered[i - 1].Precision + ordered[i].Precision) / 2.0);
        }

        return Math.Clamp(auc, 0.0, 1.0);
    }
}
