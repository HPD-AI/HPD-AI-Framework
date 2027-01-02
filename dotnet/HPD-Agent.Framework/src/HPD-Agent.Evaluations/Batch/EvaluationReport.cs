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

// ── EvaluatorFailure ─────────────────────────────────────────────────────────

public sealed record EvaluatorFailure(string EvaluatorName, string ErrorMessage);

// ── ReportCaseFailure ────────────────────────────────────────────────────────

/// <summary>A run that was not tested: a <see cref="RunOutcome.ConfigurationError"/> or an <see cref="RunOutcome.InfrastructureError"/>.</summary>
public sealed record ReportCaseFailure(
    string? CaseName,
    RunOutcome Outcome,
    RunProblem Problem);

// ── ReportCase ────────────────────────────────────────────────────────────────

public sealed record ReportCase(
    string? Name,
    string? ProviderKey,
    string? ModelId,
    string? ResponseModelId,
    EvaluationResult EvaluationResult,
    IReadOnlyList<EvaluatorFailure> EvaluatorFailures,
    TimeSpan TaskDuration,
    TimeSpan EvaluatorDuration,
    TimeSpan TotalDuration)
{
    /// <summary>What became of the run: judged, or why not. A run that was not tested is in <see cref="EvaluationReport.Failures"/>.</summary>
    public RunOutcome Outcome { get; init; } = RunOutcome.Judged;

    /// <summary>Why the run was not judged; null when it was.</summary>
    public RunProblem? Problem { get; init; }

    /// <summary>The metrics of a case whose agent failed before they could be judged. They count as not passed.</summary>
    internal IReadOnlySet<string>? UnjudgedMetrics { get; init; }
}

// ── EvaluationReport ─────────────────────────────────────────────────────────

/// <summary>
/// Aggregated result from a RunEvals batch run or RetroactiveScorer.
/// </summary>
public sealed class EvaluationReport
{
    public string ExperimentName { get; }
    public IReadOnlyList<ReportCase> Cases { get; }
    /// <summary>The runs that were not tested. They are in no pass rate, and the gate fails for them.</summary>
    public IReadOnlyList<ReportCaseFailure> Failures { get; }
    public IReadOnlyList<ReportAnalysis> Analyses { get; internal set; }

    private readonly List<PolicyViolation> _policyViolations = [];

    /// <summary>
    /// Fraction of all runs that were not tested because of the infrastructure (provider overloaded, environment not started)
    /// rather than genuine agent failures. High values indicate a flaky eval environment.
    /// Treat pass rates as unreliable when this exceeds ~2%.
    /// </summary>
    public double InfrastructureErrorRate =>
        Cases.Count + Failures.Count == 0 ? 0.0
        : (double)Failures.Count(f => f.Outcome == RunOutcome.InfrastructureError) / (Cases.Count + Failures.Count);

    public bool HasPolicyViolations => _policyViolations.Count > 0;

    public EvaluationReport(
        string experimentName,
        IReadOnlyList<ReportCase> cases,
        IReadOnlyList<ReportCaseFailure>? failures = null,
        IReadOnlyList<ReportAnalysis>? analyses = null)
    {
        ExperimentName = experimentName;
        Cases = cases;
        Failures = failures ?? [];
        Analyses = analyses ?? [];
    }

    // ── Aggregate queries ─────────────────────────────────────────────────────

    /// <summary>
    /// The share of runs that the metric says passed, of those where it says so and those where the agent failed before. Where it had nothing to
    /// judge, gave no answer, or only measures, it is in no rate.
    /// </summary>
    public double PassRate(string evaluatorName) => Cases.Select(run =>
        run.UnjudgedMetrics?.Contains(evaluatorName) == true ? false : VerdictOf(run, evaluatorName)).PassRate();

    private static bool? VerdictOf(ReportCase run, string name) => run.EvaluationResult.Metrics.TryGetValue(name, out var metric)
        ? metric.GetStatus() switch { CheckStatus.Passed => true, CheckStatus.Failed => false, _ => null } : null;

    private bool SaysWhatPassed(string name) => Cases.Any(run => run.UnjudgedMetrics?.Contains(name) == true || VerdictOf(run, name) is not null);

    /// <summary>Mean numeric score for the named metric across all cases.</summary>
    public double AverageScore(string evaluatorName)
    {
        var scores = Cases
            .Where(c => c.EvaluationResult.Metrics.TryGetValue(evaluatorName, out var m) &&
                        m is NumericMetric nm && nm.Value.HasValue)
            .Select(c => ((NumericMetric)c.EvaluationResult.Metrics[evaluatorName]).Value!.Value)
            .ToList();
        return scores.Count == 0 ? 0.0 : scores.Average();
    }

    public ScoreAggregate GetAggregate(string evaluatorName)
    {
        var scores = Cases
            .Where(c => c.EvaluationResult.Metrics.TryGetValue(evaluatorName, out var m) &&
                        m is NumericMetric nm && nm.Value.HasValue)
            .Select(c => ((NumericMetric)c.EvaluationResult.Metrics[evaluatorName]).Value!.Value)
            .ToList();

        if (scores.Count == 0) return new ScoreAggregate(0, 0, 0, 0, 0);

        return new ScoreAggregate(
            Average: scores.Average(),
            Min: scores.Min(),
            Max: scores.Max(),
            Count: scores.Count,
            PassRate: PassRate(evaluatorName));
    }

    // ── Policy violations ─────────────────────────────────────────────────────

    internal void AddPolicyViolation(IEvaluator evaluator, double passRate, string? reason = null)
        => AddPolicyViolation(evaluator.EvaluationMetricNames.FirstOrDefault() ?? evaluator.GetType().Name, passRate, reason);

    internal void AddPolicyViolation(string name, double passRate, string? reason)
        => _policyViolations.Add(new PolicyViolation(
            name,
            passRate,
            reason is null ? null : OneLine(reason)));

    /// <summary>A reason the gate fails that is about runs and not about an evaluator.</summary>
    internal void AddRunViolation(string reason) => _policyViolations.Insert(0, new PolicyViolation(null, 0, reason));

    /// <summary>How often each code occurred, with the message of the first.</summary>
    internal static string Summarize(IEnumerable<RunProblem> problems) => string.Join("; ", problems
        .GroupBy(static problem => problem.Code, StringComparer.Ordinal)
        .OrderByDescending(static group => group.Count()).ThenBy(static group => group.Key, StringComparer.Ordinal)
        .Select(static group => $"{group.Count()} {group.Key} ({OneLine(group.First().Message)})"));

    private static string OneLine(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 200 ? line : line[..200] + "…";
    }

    public string FormatPolicyViolations()
    {
        if (!HasPolicyViolations) return "(no policy violations)";
        return string.Join("\n", _policyViolations.Select(v => v.EvaluatorName is null ? $"POLICY VIOLATION: {v.Reason}" :
            $"POLICY VIOLATION: '{v.EvaluatorName}' pass rate = {FormatPercent(v.PassRate)} (expected 100%){(v.Reason is null ? "" : $": {v.Reason}")}"));
    }

    internal static string FormatPercent(double value) =>
        (value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string FormatPercentDelta(double value) =>
        (value * 100).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + "%";

    /// <summary>
    /// Throws when a <see cref="EvalPolicy.MustAlwaysPass"/> evaluator failed, a run lost its environment, or more runs were not tested than
    /// <see cref="RunEvalsOptions.AllowedInfrastructureErrors"/> allows. Intended for CI and release gates.
    /// </summary>
    public void ThrowIfPolicyViolations()
    {
        if (HasPolicyViolations)
            throw new InvalidOperationException(FormatPolicyViolations());
    }

    // ── Rendering ─────────────────────────────────────────────────────────────

    public void Print(EvaluationReport? baseline = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== {ExperimentName} ===");

        var metricNames = Cases
            .SelectMany(c => c.EvaluationResult.Metrics.Keys)
            .Distinct()
            .OrderBy(n => n)
            .ToList();

        foreach (var name in metricNames)
        {
            var rate = PassRate(name);
            var avg = AverageScore(name);
            var baselineRate = baseline?.PassRate(name);
            var delta = baselineRate.HasValue ? $" (Δ{FormatPercentDelta(rate - baselineRate.Value)})" : "";
            sb.AppendLine(SaysWhatPassed(name) ? $"  {name}: pass={FormatPercent(rate)}{delta}  avg={avg:F3}" : $"  {name}: avg={avg:F3}");
        }

        foreach (var crashed in Cases.Where(static run => run.Problem is not null).GroupBy(static run => run.Outcome))
            sb.AppendLine($"  {crashed.Key}: {crashed.Count()} of {Cases.Count + Failures.Count} runs: {Summarize(crashed.Select(static run => run.Problem!))}");

        if (Failures.Count > 0)
            sb.AppendLine($"  Not tested: {Failures.Count} of {Cases.Count + Failures.Count} runs: {Summarize(Failures.Select(static f => f.Problem))}");

        if (HasPolicyViolations)
            sb.AppendLine(FormatPolicyViolations());

        Console.Write(sb);
    }

    public string ToJson()
    {
        var cases = new JsonArray();
        foreach (var item in Cases)
        {
            var metrics = new JsonObject();
            foreach (var (name, metric) in item.EvaluationResult.Metrics)
            {
                metrics[name] = metric switch
                {
                    NumericMetric numeric => JsonValue.Create(numeric.Value),
                    BooleanMetric boolean => JsonValue.Create(boolean.Value),
                    _ => null
                };
            }

            cases.Add((JsonNode)new JsonObject
            {
                ["Name"] = item.Name,
                ["outcome"] = item.Outcome.ToString(),
                ["code"] = item.Problem?.Code,
                ["error"] = item.Problem?.Message,
                ["ProviderKey"] = item.ProviderKey,
                ["ModelId"] = item.ModelId,
                ["ResponseModelId"] = item.ResponseModelId,
                ["metrics"] = metrics,
                ["TaskDuration"] = item.TaskDuration.ToString(),
                ["evaluator_failures"] = new JsonArray([.. item.EvaluatorFailures.Select(f => (JsonNode)new JsonObject
                {
                    ["evaluator"] = f.EvaluatorName,
                    ["error"] = f.ErrorMessage
                })])
            });
        }

        var report = new JsonObject
        {
            ["experiment"] = ExperimentName,
            ["cases"] = cases,
            ["failures"] = new JsonArray([.. Failures.Select(f => (JsonNode)new JsonObject
            {
                ["Name"] = f.CaseName,
                ["outcome"] = f.Outcome.ToString(),
                ["code"] = f.Problem.Code,
                ["error"] = f.Problem.Message
            })]),
            ["infrastructure_error_rate"] = InfrastructureErrorRate
        };
        return report.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// Writes a structured HTML report to <paramref name="outputPath"/>.
    /// Produces a self-contained HTML file with a per-metric summary table,
    /// per-case result grid, failure list, and policy violation details.
    /// Does not depend on MS HtmlReportWriter (which requires ScenarioRunResult[]
    /// with full conversation history — incompatible with EvaluationReport's data model).
    /// </summary>
    public async Task WriteHtmlAsync(string outputPath)
    {
        var metricNames = Cases
            .SelectMany(c => c.EvaluationResult.Metrics.Keys)
            .Distinct()
            .OrderBy(n => n)
            .ToList();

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
        sb.AppendLine(".tag-pass{background:#d4edda;color:#1a7a1a}.tag-fail{background:#f8d7da;color:#c0392b}");
        sb.AppendLine("</style></head><body>");

        // Header
        sb.AppendLine($"<h1>Evaluation Report: {HtmlEncode(ExperimentName)}</h1>");
        sb.AppendLine($"<p>Generated: {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC &nbsp;|&nbsp; " +
                      $"Cases: {Cases.Count} &nbsp;|&nbsp; Not tested: {Failures.Count}</p>");

        if (HasPolicyViolations)
        {
            sb.AppendLine("<div style=\"background:#fdf3cd;border:1px solid #f0c040;padding:.75rem 1rem;border-radius:.3rem;margin-bottom:1rem\">");
            sb.AppendLine("<strong class=\"warn\">&#9888; Policy Violations</strong><br>");
            foreach (var line in FormatPolicyViolations().Split('\n', StringSplitOptions.RemoveEmptyEntries))
                sb.AppendLine($"<code>{HtmlEncode(line)}</code><br>");
            sb.AppendLine("</div>");
        }

        if (InfrastructureErrorRate > 0.02)
        {
            sb.AppendLine($"<div style=\"background:#fff3cd;border:1px solid #ffc107;padding:.5rem .75rem;border-radius:.3rem;margin-bottom:1rem\">");
            sb.AppendLine($"<strong class=\"warn\">&#9888; Infrastructure error rate: {FormatPercent(InfrastructureErrorRate)}</strong> — " +
                          "results may be unreliable; consider re-running affected cases.</div>");
        }

        // Per-metric summary table
        if (metricNames.Count > 0)
        {
            sb.AppendLine("<h2>Metric Summary</h2>");
            sb.AppendLine("<table><thead><tr><th>Metric</th><th>Pass Rate</th><th>Avg Score</th></tr></thead><tbody>");
            foreach (var name in metricNames)
            {
                var rate = PassRate(name);
                var avg = AverageScore(name);
                var cls = rate >= 1.0 ? "pass" : rate >= 0.8 ? "" : "fail";
                sb.AppendLine($"<tr><td>{HtmlEncode(name)}</td>" +
                              (SaysWhatPassed(name) ? $"<td class=\"{cls}\">{FormatPercent(rate)}</td>" : "<td>—</td>") +
                              $"<td>{avg:F3}</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        // Per-case results
        if (Cases.Count > 0)
        {
            sb.AppendLine("<h2>Cases</h2>");
            sb.AppendLine("<table><thead><tr><th>Case</th><th>Outcome</th><th>Provider</th><th>Model</th><th>Response Model</th>");
            foreach (var name in metricNames)
                sb.AppendLine($"<th>{HtmlEncode(name)}</th>");
            sb.AppendLine("<th>Task ms</th><th>Eval ms</th></tr></thead><tbody>");

            foreach (var c in Cases)
            {
                sb.AppendLine($"<tr><td>{HtmlEncode(c.Name ?? "(unnamed)")}</td>");
                sb.AppendLine($"<td>{HtmlEncode(c.Problem is null ? c.Outcome.ToString() : $"{c.Outcome}: {c.Problem.Message}")}</td>");
                sb.AppendLine($"<td>{HtmlEncode(c.ProviderKey ?? "")}</td>");
                sb.AppendLine($"<td>{HtmlEncode(c.ModelId ?? "")}</td>");
                sb.AppendLine($"<td>{HtmlEncode(c.ResponseModelId ?? "")}</td>");
                foreach (var name in metricNames)
                {
                    if (c.EvaluationResult.Metrics.TryGetValue(name, out var metric))
                    {
                        var (display, cls) = FormatMetric(metric);
                        sb.AppendLine($"<td><span class=\"tag tag-{cls}\">{display}</span></td>");
                    }
                    else
                    {
                        sb.AppendLine("<td>—</td>");
                    }
                }
                sb.AppendLine($"<td>{c.TaskDuration.TotalMilliseconds:F0}</td>");
                sb.AppendLine($"<td>{c.EvaluatorDuration.TotalMilliseconds:F0}</td>");
                sb.AppendLine("</tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        // Failures
        if (Failures.Count > 0)
        {
            sb.AppendLine("<h2>Not tested</h2>");
            sb.AppendLine("<table><thead><tr><th>Case</th><th>Outcome</th><th>Code</th><th>Error</th></tr></thead><tbody>");
            foreach (var f in Failures)
            {
                sb.AppendLine($"<tr><td>{HtmlEncode(f.CaseName ?? "(unnamed)")}</td>" +
                              $"<td>{HtmlEncode(f.Outcome.ToString())}</td>" +
                              $"<td>{HtmlEncode(f.Problem.Code)}</td>" +
                              $"<td>{HtmlEncode(f.Problem.Message)}</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        sb.AppendLine("</body></html>");

        await File.WriteAllTextAsync(outputPath, sb.ToString()).ConfigureAwait(false);
    }

    private static string HtmlEncode(string text)
        => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static (string display, string cls) FormatMetric(EvaluationMetric metric) => metric switch
    {
        BooleanMetric bm when bm.Value == true  => ("✓", "pass"),
        BooleanMetric bm when bm.Value == false => ("✗", "fail"),
        NumericMetric nm when nm.Value.HasValue  => ($"{nm.Value.Value:F2}", nm.GetStatus() is not (CheckStatus.Failed or CheckStatus.Error) ? "pass" : "fail"),
        _ => ("—", "pass"),
    };

    // ── Private ───────────────────────────────────────────────────────────────


    private sealed record PolicyViolation(string? EvaluatorName, double PassRate, string? Reason);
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

        foreach (var reportCase in report.Cases)
        {
            if (!TryReadBinaryMetric(reportCase.EvaluationResult, _predictedMetricName, _threshold, _positiveLabel, out bool predicted) ||
                !TryReadBinaryMetric(reportCase.EvaluationResult, _expectedMetricName, _threshold, _positiveLabel, out bool expected))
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
        EvaluationResult result,
        string metricName,
        double threshold,
        string positiveLabel,
        out bool value)
    {
        value = false;
        if (!result.Metrics.TryGetValue(metricName, out var metric))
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

        foreach (var reportCase in report.Cases)
        {
            if (!TryReadScore(reportCase.EvaluationResult, _scoreMetricName, out var score) ||
                !ConfusionMatrixAnalyzer.TryReadBinaryMetric(
                    reportCase.EvaluationResult,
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

    private static bool TryReadScore(EvaluationResult result, string metricName, out double score)
    {
        score = 0.0;
        if (!result.Metrics.TryGetValue(metricName, out var metric))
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
