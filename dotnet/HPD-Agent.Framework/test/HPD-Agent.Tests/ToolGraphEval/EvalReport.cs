using System.Globalization;
using System.Text;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>
/// Writes the evaluation as markdown: a summary per model and configuration (plan failures and provider failures counted apart),
/// one row per task, the most common plan mistakes with examples, the provider failures, and token totals.
/// </summary>
internal static class EvalReport
{
    private const int ExamplesPerCode = 3;

    public static string ToMarkdown(IReadOnlyList<EvalTaskResult> results, IReadOnlyList<string>? secrets = null)
    {
        var text = new StringBuilder();
        text.AppendLine("# ToolGraph evaluation");
        text.AppendLine();
        text.AppendLine("Models: " + string.Join(", ", results.Select(static r => r.Model).Distinct(StringComparer.Ordinal)));
        text.AppendLine();
        text.AppendLine("A plan failure is a model that did not get the job done. A provider failure is a task the provider could not answer (retried at most twice, or a safety block); it says nothing about the plans, so the plan metrics leave it out.");
        text.AppendLine();
        text.AppendLine("## Summary");
        text.AppendLine();
        text.AppendLine("| Model | Config | Tasks | Passed | Plan failures | Provider failures | Used the graph | First-try valid | Valid after correction | Graph tool tokens | Mean layer wait (ms) | Max layer wait (ms) | Input tokens | Output tokens |");
        text.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var group in results.GroupBy(static r => (r.Model, r.Config)))
        {
            var all = group.ToList();
            var answered = all.Where(static r => r.ProviderFailure is null).ToList();
            var graph = answered.Where(static r => r.UsedGraph).ToList();
            var waits = answered.SelectMany(static r => r.LayerWaits).ToList();
            text.AppendLine(string.Join(" | ", new[]
            {
                "| " + group.Key.Model, group.Key.Config,
                Number(all.Count),
                Number(all.Count(static r => r.Status == EvalStatus.Passed)),
                Number(all.Count(static r => r.Status == EvalStatus.PlanFailure)),
                Number(all.Count(static r => r.Status == EvalStatus.ProviderFailure)),
                IsBaseline(group.Key.Config) ? "n/a" : Ratio(graph.Count, answered.Count),
                Ratio(graph.Count(static r => r.FirstTryValid == true), graph.Count),
                Ratio(graph.Count(static r => r.ValidAfterCorrection), graph.Count(static r => r.FirstTryValid == false)),
                Number(answered.Select(static r => r.GraphToolTokens).DefaultIfEmpty().Max()),
                waits.Count == 0 ? "-" : waits.Average(static w => w.TotalWaitMs / w.Calls).ToString("F1", CultureInfo.InvariantCulture),
                waits.Count == 0 ? "-" : waits.Max(static w => w.MaxWaitMs).ToString("F1", CultureInfo.InvariantCulture),
                Tokens(all.Sum(static r => r.InputTokens), all.Any(static r => r.TokensEstimated)),
                Tokens(all.Sum(static r => r.OutputTokens), all.Any(static r => r.TokensEstimated)) + " |"
            }));
        }
        text.AppendLine();
        text.AppendLine(TokenTotals(results));
        text.AppendLine();
        AppendBaselineComparison(text, results);
        text.AppendLine("## Tasks");
        text.AppendLine();
        text.AppendLine("| Task | Model | Config | Result | Graph calls | Direct calls | Step calls | First try | Corrected | Rejections | Model requests | Provider retries | Input tokens | Output tokens | Layer wait max (ms) | Wall (ms) | Graph-only check | Failure |");
        text.AppendLine("|---|---|---|---|---:|---:|---:|---|---|---|---:|---:|---:|---:|---:|---:|---|---|");
        foreach (var r in results.OrderBy(static r => r.TaskId, StringComparer.Ordinal).ThenBy(static r => r.Model, StringComparer.Ordinal).ThenBy(static r => r.Config, StringComparer.Ordinal))
        {
            text.AppendLine(string.Join(" | ", new[]
            {
                "| " + r.TaskId, r.Model, r.Config,
                r.Status switch { EvalStatus.Passed => "pass", EvalStatus.PlanFailure => "FAIL", _ => "PROVIDER FAILURE" },
                Number(r.GraphCalls), Number(r.DirectCalls), Number(r.StepCalls),
                r.FirstTryValid is null ? "-" : r.FirstTryValid.Value ? "valid" : "invalid",
                r.ValidAfterCorrection ? "yes" : "-",
                r.RejectionCodes.Count == 0 ? "-" : string.Join(",", r.RejectionCodes.Distinct()),
                Number(r.ModelRequests), Number(r.ProviderRetries),
                Tokens(r.InputTokens, r.TokensEstimated), Tokens(r.OutputTokens, r.TokensEstimated),
                r.LayerWaits.Count == 0 ? "-" : r.LayerWaits.Max(static w => w.MaxWaitMs).ToString("F1", CultureInfo.InvariantCulture),
                r.WallMs.ToString("F0", CultureInfo.InvariantCulture), r.GraphOnly ?? "-",
                Escape(r.Failure) + " |"
            }));
        }

        text.AppendLine();
        text.AppendLine("## Plan mistakes");
        text.AppendLine();
        var mistakes = results.SelectMany(static r => r.Rejections.Select(rejection => (Result: r, Rejection: rejection)))
            .GroupBy(static pair => pair.Rejection.Code, StringComparer.Ordinal)
            .OrderByDescending(static group => group.Count()).ThenBy(static group => group.Key, StringComparer.Ordinal)
            .ToList();
        if (mistakes.Count == 0)
            text.AppendLine("No plan was rejected.");
        foreach (var group in mistakes)
        {
            text.AppendLine($"### `{group.Key}` ({group.Count()})");
            text.AppendLine();
            foreach (var (result, rejection) in group.Take(ExamplesPerCode))
            {
                text.AppendLine($"- {result.TaskId} ({result.Model}, {result.Config})" + (rejection.Path is null ? "" : $" at `{rejection.Path}`") + ": " + Escape(rejection.Message));
                if (rejection.Plan.Length != 0)
                    text.AppendLine("  `" + rejection.Plan.Replace("`", "'", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal) + "`");
            }
            text.AppendLine();
        }

        var providerFailures = results.Where(static r => r.ProviderFailure is not null).ToList();
        text.AppendLine("## Provider failures");
        text.AppendLine();
        if (providerFailures.Count == 0)
            text.AppendLine("None.");
        foreach (var r in providerFailures)
            text.AppendLine($"- {r.TaskId} ({r.Model}, {r.Config}): {r.ProviderFailure!.Kind} after {r.ProviderFailure.Attempts} attempt(s): {Escape(r.ProviderFailure.Message)}");

        return EvalRedaction.Scrub(text.ToString(), secrets);
    }

    private static bool IsBaseline(string config) => string.Equals(config, EvalConfig.Baseline.Name, StringComparison.Ordinal);

    private const string LargeResultTool = "BigReport";

    /// <summary>
    /// Per model with a baseline run: the graph configuration (minimal schema) against the baseline, side by side, then task by task.
    /// Only tasks the provider answered under both are compared; tokens are counted the same way in both (provider usage, else an estimate marked <c>~</c>).
    /// </summary>
    private static void AppendBaselineComparison(StringBuilder text, IReadOnlyList<EvalTaskResult> results)
    {
        foreach (var model in results.Select(static r => r.Model).Distinct(StringComparer.Ordinal))
        {
            var graphRuns = results.Where(r => r.Model == model && r.Config == EvalConfig.DiagramAndMinimalSchema.Name).ToDictionary(static r => r.TaskId, StringComparer.Ordinal);
            var baselineRuns = results.Where(r => r.Model == model && IsBaseline(r.Config)).ToDictionary(static r => r.TaskId, StringComparer.Ordinal);
            if (baselineRuns.Count == 0 || graphRuns.Count == 0) continue;
            var ids = graphRuns.Keys.Where(baselineRuns.ContainsKey).Where(id => graphRuns[id].ProviderFailure is null && baselineRuns[id].ProviderFailure is null)
                .OrderBy(static id => id, StringComparer.Ordinal).ToList();
            var graph = ids.Select(id => graphRuns[id]).ToList();
            var baseline = ids.Select(id => baselineRuns[id]).ToList();
            var estimated = graph.Concat(baseline).Any(static r => r.TokensEstimated);

            text.AppendLine($"## Graph vs baseline: {model}");
            text.AppendLine();
            text.AppendLine($"The graph configuration is \"{EvalConfig.DiagramAndMinimalSchema.Name}\"; the baseline is \"{EvalConfig.Baseline.Name}\" (same tasks, tools, system prompt and model; ToolGraph not configured). {ids.Count} task(s) the provider answered in both; outcome checks are identical in both.");
            text.AppendLine();
            text.AppendLine("| Metric | Graph (minimal) | Baseline (no graph) |");
            text.AppendLine("|---|---:|---:|");
            text.AppendLine($"| Passed | {graph.Count(static r => r.Passed)}/{graph.Count} ({Percent(graph.Count(static r => r.Passed), graph.Count)}) | {baseline.Count(static r => r.Passed)}/{baseline.Count} ({Percent(baseline.Count(static r => r.Passed), baseline.Count)}) |");
            text.AppendLine($"| Model requests, mean | {Mean(graph.Select(static r => (double)r.ModelRequests))} | {Mean(baseline.Select(static r => (double)r.ModelRequests))} |");
            text.AppendLine($"| Model requests, total | {graph.Sum(static r => r.ModelRequests)} | {baseline.Sum(static r => r.ModelRequests)} |");
            text.AppendLine($"| Direct tool calls (made by the model), total | {graph.Sum(static r => r.DirectCalls)} | {baseline.Sum(static r => r.DirectCalls)} |");
            text.AppendLine($"| Tool calls made by plan steps, total | {graph.Sum(static r => r.StepCalls)} | n/a |");
            text.AppendLine($"| Input tokens, total | {Tokens(graph.Sum(static r => r.InputTokens), graph.Any(static r => r.TokensEstimated))} | {Tokens(baseline.Sum(static r => r.InputTokens), baseline.Any(static r => r.TokensEstimated))} |");
            text.AppendLine($"| Output tokens, total | {Tokens(graph.Sum(static r => r.OutputTokens), graph.Any(static r => r.TokensEstimated))} | {Tokens(baseline.Sum(static r => r.OutputTokens), baseline.Any(static r => r.TokensEstimated))} |");
            text.AppendLine($"| Total tokens | {Tokens(graph.Sum(static r => r.InputTokens + r.OutputTokens), graph.Any(static r => r.TokensEstimated))} | {Tokens(baseline.Sum(static r => r.InputTokens + r.OutputTokens), baseline.Any(static r => r.TokensEstimated))} |");
            text.AppendLine($"| Wall time, mean (ms) | {Mean(graph.Select(static r => r.WallMs))} | {Mean(baseline.Select(static r => r.WallMs))} |");
            text.AppendLine();
            text.AppendLine(estimated
                ? "Tokens marked ~ are an estimate (characters divided by four) wherever the provider reported no usage; both configurations are counted the same way."
                : "Tokens are as the provider reported them in both configurations.");
            text.AppendLine();
            text.AppendLine("Per task (`*` marks where the two differ: the result, the model requests, or tokens or wall time by more than 25%):");
            text.AppendLine();
            text.AppendLine("| Task | Graph result | Baseline result | Requests (graph / baseline) | Tokens (graph / baseline) | Wall ms (graph / baseline) | Differs |");
            text.AppendLine("|---|---|---|---|---|---|---|");
            foreach (var id in ids)
            {
                var g = graphRuns[id];
                var b = baselineRuns[id];
                var differs = new List<string>();
                if (g.Passed != b.Passed) differs.Add("result");
                if (g.ModelRequests != b.ModelRequests) differs.Add("requests");
                if (Apart(g.InputTokens + g.OutputTokens, b.InputTokens + b.OutputTokens)) differs.Add("tokens");
                if (Apart(g.WallMs, b.WallMs)) differs.Add("time");
                text.AppendLine(string.Join(" | ", new[]
                {
                    "| " + id, Result(g), Result(b),
                    $"{g.ModelRequests} / {b.ModelRequests}",
                    $"{Tokens(g.InputTokens + g.OutputTokens, g.TokensEstimated)} / {Tokens(b.InputTokens + b.OutputTokens, b.TokensEstimated)}",
                    $"{g.WallMs.ToString("F0", CultureInfo.InvariantCulture)} / {b.WallMs.ToString("F0", CultureInfo.InvariantCulture)}",
                    (differs.Count == 0 ? "" : "* " + string.Join(", ", differs)) + " |"
                }));
            }
            text.AppendLine();
            var graphOnly = ids.Where(id => baselineRuns[id].GraphOnly is not null).ToList();
            if (graphOnly.Count != 0)
            {
                text.AppendLine("Graph-only checks (judged where a plan was available, never a baseline failure):");
                text.AppendLine();
                foreach (var id in graphOnly)
                    text.AppendLine($"- {id}: graph {graphRuns[id].GraphOnly ?? "-"}; baseline {baselineRuns[id].GraphOnly}");
                text.AppendLine();
            }
            if (graphRuns.TryGetValue("large-result-feeds-step", out var gl) && baselineRuns.TryGetValue("large-result-feeds-step", out var bl)
                && gl.ProviderFailure is null && bl.ProviderFailure is null)
            {
                text.AppendLine($"Large result reaching the model (`large-result-feeds-step`, the {LargeResultTool} result of 200 rows): graph {LargeResult(gl)}; baseline {LargeResult(bl)}.");
                text.AppendLine();
            }
        }
    }

    private static string LargeResult(EvalTaskResult result)
    {
        var chars = result.ToolResultChars.GetValueOrDefault(LargeResultTool);
        return chars == 0 ? "0 characters (the result stayed out of the model's context)" : $"{chars} characters (~{chars / 4} tokens, entered the model's context)";
    }

    private static string Result(EvalTaskResult r) => r.Passed ? "pass" : "FAIL";

    private static bool Apart(double a, double b) => Math.Max(a, b) > 0 && Math.Abs(a - b) > 0.25 * Math.Max(a, b);

    private static string Percent(int part, int whole) => whole == 0 ? "-" : (100.0 * part / whole).ToString("F0", CultureInfo.InvariantCulture) + "%";

    private static string Mean(IEnumerable<double> values)
    {
        var list = values.ToList();
        return list.Count == 0 ? "-" : list.Average().ToString("F1", CultureInfo.InvariantCulture);
    }

    private static string TokenTotals(IReadOnlyList<EvalTaskResult> results)
    {
        var estimated = results.Any(static r => r.TokensEstimated);
        return $"Tokens, all runs: input {Tokens(results.Sum(static r => r.InputTokens), estimated)}, output {Tokens(results.Sum(static r => r.OutputTokens), estimated)}"
            + (estimated ? " (~ marks an estimate: characters divided by four, used where the provider reported no usage)." : " (as the provider reported them).");
    }

    private static string Tokens(long count, bool estimated) => (estimated ? "~" : "") + count.ToString(CultureInfo.InvariantCulture);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Ratio(int part, int whole) => whole == 0 ? "-" : $"{part}/{whole}";

    private static string Escape(string? text) => string.IsNullOrEmpty(text) ? "" : text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
}
