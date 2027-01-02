// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.RegularExpressions;
using HPD.Agent.Evaluations.Batch;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Xunit;

namespace HPD.Agent.Evaluations.Tests.Batch;

public sealed class EvaluationReportPageTests
{
    [Fact]
    public void AnOutputIsShownAndNeverRun()
    {
        var page = Page(Judged("<b>case", 1, "<script>ask</script>", "<img src=x onerror=alert(1)>", Check("\"quoted\"", false, "a </details> b")));

        Assert.DoesNotContain("<script>ask", page);
        Assert.DoesNotContain("<img", page);
        Assert.DoesNotContain("a </details> b", page);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", page);
        Assert.Contains("&lt;b&gt;case", page);
    }

    [Fact]
    public void ARunIsWhatTheGateSaysOfIt()
    {
        var page = Page(
            Judged("good", 1, "q", "a", Check("must", true, "yes")),
            Judged("tracked", 1, "q", "a", Check("must", true, "yes"), Check("trend", false, "low") with { Policy = EvalPolicy.TrackTrend }),
            Judged("bad", 1, "q", "a", Check("must", false, "no")),
            Ended("crashed", RunOutcome.AgentFailed, "agent_failed"),
            Ended("lost", RunOutcome.InfrastructureError, "environment_start_failed"));

        Assert.Contains("2 of 4 that were tested", page);
        Assert.Equal(["false", "false", "true", "true", "false"], Regex.Matches(page, "data-case data-failed=\"(\\w+)\"").Select(static match => match.Groups[1].Value));
        Assert.Equal(["false", "false", "false", "false", "true"], Regex.Matches(page, "data-failed=\"\\w+\" data-lost=\"(\\w+)\"").Select(static match => match.Groups[1].Value));
        Assert.Contains("Failed, tracked", page);
        Assert.Contains("Why it failed", page);
    }

    [Fact]
    public void ARunThatWasNotTestedIsNotCountedAgainstItsCase()
    {
        var page = Page(Judged("one", 1, "q", "a", Check("must", true, "yes")), Ended("one", RunOutcome.InfrastructureError, "environment_start_failed") with { Repeat = 2 });

        Assert.Contains("1 of 1 passed · 1 not tested", page);
        Assert.Contains("1/1</span>", page);
    }

    [Fact]
    public void ABatchThatOnlyMeasuresDidNotFail()
    {
        var metric = new NumericMetric("latency", 2.4);
        var page = Page(Judged("one", 1, "q", "a", new CheckResult("latency", "1", EvalPolicy.TrackTrend, CheckStatus.Measured, metric, [])));

        Assert.Contains("Nothing checked", page);
        Assert.Contains("only measures", page);
        Assert.DoesNotContain("Why it failed", page);
    }

    [Fact]
    public void AnEmptyReportIsAPage() => Assert.EndsWith("</html>", Page().TrimEnd());

    /// <summary>The stylesheet is made beforehand, so a class that it lacks would do nothing and nobody would be told.</summary>
    [Fact]
    public void TheStylesheetHasEveryClassOfThePage()
    {
        var page = Page(
            Judged("full", 1, "q", "a", Check("must", true, "yes"), Check("fails", false, "no"), Check("tracked", false, "no") with { Policy = EvalPolicy.TrackTrend }),
            Judged("full", 2, "q", "", Check("must", true, "yes")) with { CleanupProblem = "left over" },
            Judged("silent", 1, "q", "a"),
            Ended("crashed", RunOutcome.AgentFailed, "agent_failed"),
            Ended("lost", RunOutcome.InfrastructureError, "environment_start_failed"));
        var style = Regex.Match(page, "<style>(.*?)</style>", RegexOptions.Singleline).Groups[1].Value.Replace("\\", "");
        var body = page[page.IndexOf("<body", StringComparison.Ordinal)..page.LastIndexOf("<script>", StringComparison.Ordinal)];

        var missing = Regex.Matches(body, "class=\"([^\"]*)\"").SelectMany(static match => match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            // A group only names what others refer to.
            .Where(static name => !name.StartsWith("group/", StringComparison.Ordinal)).Distinct()
            .Where(name => !style.Contains("." + System.Net.WebUtility.HtmlDecode(name), StringComparison.Ordinal)).ToList();

        Assert.True(missing.Count == 0, $"Run npm run build:evaluation-report in typescript/hpd-ai-studio/shell. Missing: {string.Join(", ", missing)}");
    }

    [Fact]
    public void ThePageNeedsNothingElse() =>
        Assert.DoesNotMatch("(src|href)=\"(https?:)?//|url\\((?!data:)|@import", Page(Judged("one", 1, "q", "a", Check("must", true, "yes"))));

    private static string Page(params CaseRun[] runs) => EvaluationReportPage.Render(new EvaluationReport("nightly", runs), DateTimeOffset.UnixEpoch);

    private static CheckResult Check(string id, bool passed, string why) =>
        new(id, "1", EvalPolicy.MustAlwaysPass, passed ? CheckStatus.Passed : CheckStatus.Failed, new BooleanMetric(id, passed, why), []);

    private static CaseRun Judged(string id, int repeat, string question, string answer, params CheckResult[] checks) => new()
    {
        CaseId = id, Repeat = repeat, Attempts = 1, AgentId = "support", Outcome = RunOutcome.Judged, Checks = checks,
        Turn = new()
        {
            UserInput = question, OutputText = answer, GroundTruth = "expected", FinalResponse = new(new ChatMessage(ChatRole.Assistant, answer)), Trace = new(),
            ConversationHistory = [new(ChatRole.User, "before")], Duration = TimeSpan.FromSeconds(2),
            TurnUsage = new() { TotalTokenCount = 1200 }, ToolCalls = [new("1", "find", null, "{}", "found", TimeSpan.FromMilliseconds(20), false)],
        },
    };

    private static CaseRun Ended(string id, RunOutcome outcome, string code) =>
        new() { CaseId = id, Repeat = 1, Attempts = 2, Outcome = outcome, Problem = new(code, "why"), Checks = [new("must", "1", EvalPolicy.MustAlwaysPass, CheckStatus.NotRun, null, [])] };
}
