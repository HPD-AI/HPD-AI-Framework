using System.Globalization;
using System.Text;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>Writes the evaluation as markdown tables: a summary per configuration and one row per task and configuration.</summary>
internal static class EvalReport
{
    public static string ToMarkdown(IReadOnlyList<EvalTaskResult> results)
    {
        var text = new StringBuilder();
        text.AppendLine("## Summary");
        text.AppendLine();
        text.AppendLine("| Config | Tasks | Passed | Failed | Used the graph | First-try valid | Valid after correction | Graph tool tokens | Mean layer wait (ms) | Max layer wait (ms) |");
        text.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var group in results.GroupBy(static r => r.Config))
        {
            var all = group.ToList();
            var graph = all.Where(static r => r.UsedGraph).ToList();
            var waits = all.SelectMany(static r => r.LayerWaits).ToList();
            text.AppendLine(string.Join(" | ", new[]
            {
                "| " + group.Key,
                all.Count.ToString(CultureInfo.InvariantCulture),
                all.Count(static r => r.Passed).ToString(CultureInfo.InvariantCulture),
                all.Count(static r => !r.Passed).ToString(CultureInfo.InvariantCulture),
                Ratio(graph.Count, all.Count),
                Ratio(graph.Count(static r => r.FirstTryValid == true), graph.Count),
                Ratio(graph.Count(static r => r.ValidAfterCorrection), graph.Count(static r => r.FirstTryValid == false)),
                all.Select(static r => r.GraphToolTokens).DefaultIfEmpty().Max().ToString(CultureInfo.InvariantCulture),
                waits.Count == 0 ? "-" : waits.Average(static w => w.TotalWaitMs / w.Calls).ToString("F1", CultureInfo.InvariantCulture),
                waits.Count == 0 ? "-" : waits.Max(static w => w.MaxWaitMs).ToString("F1", CultureInfo.InvariantCulture)
            }) + " |");
        }
        text.AppendLine();
        text.AppendLine("## Tasks");
        text.AppendLine();
        text.AppendLine("| Task | Config | Result | Graph calls | Direct calls | Step calls | First try | Corrected | Rejections | Model requests | Layer wait max (ms) | Failure |");
        text.AppendLine("|---|---|---|---:|---:|---:|---|---|---|---:|---:|---|");
        foreach (var r in results.OrderBy(static r => r.TaskId, StringComparer.Ordinal).ThenBy(static r => r.Config, StringComparer.Ordinal))
        {
            text.AppendLine(string.Join(" | ", new[]
            {
                "| " + r.TaskId, r.Config, r.Passed ? "pass" : "FAIL",
                r.GraphCalls.ToString(CultureInfo.InvariantCulture), r.DirectCalls.ToString(CultureInfo.InvariantCulture), r.StepCalls.ToString(CultureInfo.InvariantCulture),
                r.FirstTryValid is null ? "-" : r.FirstTryValid.Value ? "valid" : "invalid",
                r.ValidAfterCorrection ? "yes" : "-",
                r.RejectionCodes.Count == 0 ? "-" : string.Join(",", r.RejectionCodes.Distinct()),
                r.ModelRequests.ToString(CultureInfo.InvariantCulture),
                r.LayerWaits.Count == 0 ? "-" : r.LayerWaits.Max(static w => w.MaxWaitMs).ToString("F1", CultureInfo.InvariantCulture),
                Escape(r.Failure) + " |"
            }));
        }
        return text.ToString();
    }

    private static string Ratio(int part, int whole) => whole == 0 ? "-" : $"{part}/{whole}";

    private static string Escape(string? text) => string.IsNullOrEmpty(text) ? "" : text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
}
