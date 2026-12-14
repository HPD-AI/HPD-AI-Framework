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
                Ratio(graph.Count, answered.Count),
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
        text.AppendLine("## Tasks");
        text.AppendLine();
        text.AppendLine("| Task | Model | Config | Result | Graph calls | Direct calls | Step calls | First try | Corrected | Rejections | Model requests | Provider retries | Input tokens | Output tokens | Layer wait max (ms) | Failure |");
        text.AppendLine("|---|---|---|---|---:|---:|---:|---|---|---|---:|---:|---:|---:|---:|---|");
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
