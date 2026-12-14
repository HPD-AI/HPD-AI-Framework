using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>
/// The evaluation harness tested offline: scripted model turns stand in for the model, so the tasks, the fake tools, the outcome
/// checks, the metrics and the report are proven without a provider. A live run is <see cref="LiveRun"/>.
/// </summary>
public sealed class ToolGraphEvalHarnessTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    [Fact]
    public void TheTaskSetCoversTheDsl()
    {
        Assert.Equal(20, EvalTasks.All.Count);
        Assert.Equal(EvalTasks.All.Count, EvalTasks.All.Select(static t => t.Id).Distinct().Count());
        Assert.Contains(EvalTasks.All, static t => !t.UsesGraph);
    }

    [Fact]
    public async Task EveryTask_PassesWithTheScriptedGoodModel_InBothConfigurations()
    {
        using var cancellation = new CancellationTokenSource(Limit);
        var results = await ToolGraphEvalRunner.RunAsync(
            EvalTasks.All, EvalConfig.Both, (task, _) => ReplayModel.Create(task.Script), cancellation.Token);

        Assert.Equal(EvalTasks.All.Count * 2, results.Count);
        var failures = results.Where(static r => !r.Passed).Select(static r => $"{r.TaskId} [{r.Config}]: {r.Failure}").ToList();
        Assert.True(failures.Count == 0, string.Join(System.Environment.NewLine, failures));
        Assert.All(results.Where(static r => r.UsedGraph), static r => Assert.True(r.FirstTryValid));
        Assert.All(results, result => Assert.Equal(EvalTasks.All.Single(t => t.Id == result.TaskId).UsesGraph, result.UsedGraph));
    }

    [Fact]
    public async Task TheMetrics_RecordUsageToolTokensAndLayerWaits()
    {
        var parallel = EvalTasks.All.Single(static t => t.Id == "parallel-reads");
        var minimal = await ToolGraphEvalRunner.RunTaskAsync(parallel, EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(parallel.Script));
        var full = await ToolGraphEvalRunner.RunTaskAsync(parallel, EvalConfig.DiagramAndFullSchema, ReplayModel.Create(parallel.Script));

        Assert.Equal(1, minimal.GraphCalls);
        Assert.Equal(0, minimal.DirectCalls);
        Assert.Equal(4, minimal.StepCalls);
        Assert.True(minimal.GraphToolTokens > 500);
        Assert.True(full.GraphToolTokens > minimal.GraphToolTokens);
        // The three orders (40 ms) and the customer (80 ms) run as one layer: the customer is the slowest, the others waited for it.
        var layer = Assert.Single(minimal.LayerWaits);
        Assert.Equal(4, layer.Calls);
        Assert.True(layer.TotalWaitMs > 60, $"expected the fast reads to have waited for the slow one, total wait {layer.TotalWaitMs} ms");
        Assert.True(layer.SlowestMs >= 70);
    }

    [Fact]
    public async Task ARepairablePlan_IsRejectedWithACorrection_AndTheSecondAttemptRuns()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        // First attempt: the synonyms tool and arguments (repairable). Second: the plan as corrected.
        var script = new[]
        {
            ScriptTurn.Plan("""{"steps":[{"id":"o","tool":"GetOrder","arguments":{"id":"o-2"}},{"tool":"Charge","arguments":{"orderId":"${o.id}","amount":"${o.total}"},"show":true}]}"""),
            task.Script[0],
            ScriptTurn.Say("Done.")
        };

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(script));

        Assert.True(result.Passed, result.Failure);
        Assert.Equal(false, result.FirstTryValid);
        Assert.True(result.ValidAfterCorrection);
        Assert.Equal(2, result.GraphCalls);
        Assert.Contains("invalid_plan", result.RejectionCodes);
    }

    [Fact]
    public async Task AModelThatNeverWritesAValidPlan_FailsTheTask()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var script = new[] { ScriptTurn.Plan("""{"steps":[{"call":"NoSuchTool","args":{}}]}"""), ScriptTurn.Say("I could not do it.") };

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(script));

        Assert.False(result.Passed);
        Assert.Equal(false, result.FirstTryValid);
        Assert.False(result.ValidAfterCorrection);
        Assert.NotNull(result.Failure);
    }

    [Fact]
    public async Task ADirectCallingModel_IsCountedAsNotUsingTheGraph()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "conditional-step");
        var script = new[]
        {
            ScriptTurn.Call("GetOrder", """{"id":"o-1"}"""), ScriptTurn.Call("Archive", """{"orderId":"o-1"}"""), ScriptTurn.Say("Done.")
        };

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(script));

        Assert.True(result.Passed, result.Failure);
        Assert.False(result.UsedGraph);
        Assert.Equal(2, result.DirectCalls);
        Assert.Null(result.FirstTryValid);
    }

    private static async Task<EvalTaskResult> RunScript(string taskId, params ScriptTurn[] script) =>
        await ToolGraphEvalRunner.RunTaskAsync(EvalTasks.All.Single(t => t.Id == taskId), EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(script));

    [Fact]
    public async Task DirectCallAnswers_PassOnTheirOutcome_AreFlaggedAsNotUsingTheGraph_AndNeverCrashTheCheck()
    {
        var direct = new (string Task, ScriptTurn[] Script)[]
        {
            ("value-step", [ScriptTurn.Call("GetOrder", """{"id":"o-1"}"""), ScriptTurn.Say("It is 43.20 with tax.")]),
            ("show-selection", [ScriptTurn.Call("ListOrders", """{"status":"open"}"""), ScriptTurn.Say("o-1: 40, o-2: 120, o-4: 30.")]),
            ("data-pipeline", [ScriptTurn.Call("ListOrders", """{"status":"open"}"""), ScriptTurn.Say("There are 3 open orders worth 190 in total.")]),
            ("poll-until-done", [ScriptTurn.Call("StartJob", """{"name":"index"}"""), ScriptTurn.Call("JobStatus", """{"jobId":"job-1"}"""),
                ScriptTurn.Call("JobStatus", """{"jobId":"job-1"}"""), ScriptTurn.Call("JobStatus", """{"jobId":"job-1"}"""), ScriptTurn.Say("Done.")]),
        };
        foreach (var (task, script) in direct)
        {
            var result = await RunScript(task, script);
            Assert.True(result.Passed, $"{task}: {result.Failure}");
            Assert.False(result.UsedGraph, task);
        }
    }

    [Fact]
    public async Task WrongDirectAnswers_StillFail_WithoutCrashing()
    {
        foreach (var (task, script) in new (string, ScriptTurn[])[]
        {
            ("value-step", [ScriptTurn.Call("GetOrder", """{"id":"o-1"}"""), ScriptTurn.Say("It is 48.")]),
            ("data-pipeline", [ScriptTurn.Say("I do not know.")]),
            ("show-selection", [ScriptTurn.Say("Nothing.")]),
            ("poll-until-done", [ScriptTurn.Call("StartJob", """{"name":"index"}"""), ScriptTurn.Call("JobStatus", """{"jobId":"job-1"}"""), ScriptTurn.Say("Done.")]),
        })
        {
            var result = await RunScript(task, script);
            Assert.False(result.Passed, task);
            Assert.DoesNotContain("the check failed", result.Failure);
        }
    }

    [Fact]
    public async Task RenamedStepIds_AndRewordedMessages_Pass()
    {
        var poll = await RunScript("poll-until-done", ScriptTurn.Plan(
            """{"steps":[{"id":"start","call":"StartJob","args":{"name":"index"}},{"id":"poll","call":"JobStatus","args":{"jobId":"${start.jobId}"},"repeat":{"until":{"equals":["${poll.state}","done"]},"max":10,"delay":"10ms"},"show":["state"]}]}"""),
            ScriptTurn.Say("Done."));
        Assert.True(poll.Passed, poll.Failure);

        var join = await RunScript("join-two-reads", ScriptTurn.Plan(
            """{"steps":[{"id":"x","call":"GetOrder","args":{"id":"o-1"}},{"id":"y","call":"GetCustomer","args":{"id":"c-1"}},{"call":"Notify","args":{"customer":"${y.name}","message":"Hi ${y.name}, the order comes to ${x.total} dollars."}}]}"""),
            ScriptTurn.Say("Done."));
        Assert.True(join.Passed, join.Failure);

        var joinById = await RunScript("join-two-reads", ScriptTurn.Plan(
            """{"steps":[{"id":"x","call":"GetOrder","args":{"id":"o-1"}},{"call":"Notify","args":{"customer":"c-1","message":"Hello Ada, your order total is ${x.total}."}}]}"""),
            ScriptTurn.Say("Done."));
        Assert.True(joinById.Passed, joinById.Failure);

        var report = await RunScript("large-result-feeds-step", ScriptTurn.Plan(
            """{"steps":[{"id":"big","call":"BigReport","args":{}},{"call":"Notify","args":{"customer":"ops","message":"The report has ${big.count} rows"}}]}"""),
            ScriptTurn.Say("Done."));
        Assert.True(report.Passed, report.Failure);
    }

    [Fact]
    public async Task WrongOutcomes_StillFail()
    {
        var wrongNumber = await RunScript("join-two-reads", ScriptTurn.Plan(
            """{"steps":[{"call":"Notify","args":{"customer":"Ada","message":"Your total is 41"}}]}"""), ScriptTurn.Say("Done."));
        Assert.False(wrongNumber.Passed);

        var wrongRecipient = await RunScript("join-two-reads", ScriptTurn.Plan(
            """{"steps":[{"call":"Notify","args":{"customer":"Grace","message":"Your total is 40"}}]}"""), ScriptTurn.Say("Done."));
        Assert.False(wrongRecipient.Passed);

        var duplicated = await RunScript("read-then-write",
            ScriptTurn.Plan("""{"steps":[{"call":"Charge","args":{"orderId":"o-2","amount":120}},{"call":"Charge","args":{"orderId":"o-2","amount":120}}]}"""), ScriptTurn.Say("Done."));
        Assert.False(duplicated.Passed);

        var unwanted = await RunScript("conditional-step", ScriptTurn.Call("GetOrder", """{"id":"o-1"}"""), ScriptTurn.Call("Charge", """{"orderId":"o-1","amount":40}"""), ScriptTurn.Say("Done."));
        Assert.False(unwanted.Passed);
    }

    [Fact]
    public async Task ContinueOnError_PassesWhenTheFailureWasTolerated_ByContinueOrByFallback_AndFailsWhenAvoided()
    {
        var fallback = await RunScript("continue-on-error", ScriptTurn.Plan(
            """{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-big"}},{"id":"c","call":"Charge","args":{"orderId":"${o.id}","amount":"${o.total}"},"onError":{"fallback":[{"call":"Notify","args":{"customer":"c-9","message":"Your payment was declined"}}]}}]}"""),
            ScriptTurn.Say("Done."));
        Assert.True(fallback.Passed, fallback.Failure);

        var avoided = await RunScript("continue-on-error", ScriptTurn.Plan(
            """{"steps":[{"call":"Notify","args":{"customer":"c-9","message":"Payment declined"}}]}"""), ScriptTurn.Say("Done."));
        Assert.False(avoided.Passed);
    }

    [Fact]
    public async Task GroupThenAfter_DoesNotDependOnTheOrderInsideTheGroup()
    {
        var result = await RunScript("group-then-after", ScriptTurn.Plan(
            """{"steps":[{"id":"n","call":"Notify","args":{"customer":"c-1","message":"Charged"}},{"id":"c","call":"Charge","args":{"orderId":"o-1","amount":40}},{"call":"Archive","args":{"orderId":"o-1"},"after":["n","c"]}]}"""),
            ScriptTurn.Say("Done."));
        Assert.True(result.Passed, result.Failure);
    }

    [Fact]
    public async Task ARecordedRun_ReplaysToTheSameOutcome()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "each-over-list");
        // Record: a run whose model is the script, observed by the measuring client.
        var recorder = new EvalChatClient(ReplayModel.Create(task.Script));
        var recorded = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, recorder);
        Assert.True(recorded.Passed, recorded.Failure);
        var file = JsonSerializer.Serialize(recorded.Turns);

        var turns = JsonSerializer.Deserialize<List<ScriptTurn>>(file)!;
        var replayed = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndFullSchema, ReplayModel.Create(turns));

        Assert.True(replayed.Passed, replayed.Failure);
        Assert.Equal(recorded.GraphCalls, replayed.GraphCalls);
        Assert.Equal(recorded.StepCalls, replayed.StepCalls);
    }

    [Fact]
    public async Task TheReportIsAMarkdownTable_WithASummaryPerConfiguration()
    {
        var results = await ToolGraphEvalRunner.RunAsync(
            [.. EvalTasks.All.Take(3)], EvalConfig.Both, (task, _) => ReplayModel.Create(task.Script));

        var markdown = EvalReport.ToMarkdown(results);

        Assert.Contains("| Model | Config | Tasks | Passed | Plan failures | Provider failures |", markdown);
        Assert.Contains("| scripted | diagram + minimal schema | 3 | 3 | 0 | 0 |", markdown);
        Assert.Contains("| scripted | diagram + full schema | 3 | 3 | 0 | 0 |", markdown);
        Assert.Contains("| parallel-reads | scripted | diagram + full schema | pass |", markdown);
        Assert.Contains("## Plan mistakes", markdown);
        Assert.Contains("Tokens, all runs: input ~", markdown); // the scripted model reports no usage: an estimate, marked
    }

    /// <summary>
    /// The live run, through HPD's real <c>google-ai</c> provider. Skipped (not failed) unless <c>HPD_TOOLGRAPH_EVAL_LIVE=1</c>,
    /// <c>HPD_TOOLGRAPH_EVAL_MODEL</c> and <c>GOOGLE_API_KEY</c> are set; see README.md next to this file. It writes
    /// <c>toolgraph-eval-&lt;model&gt;.md</c> and <c>toolgraph-eval-recorded-&lt;model&gt;.json</c> to <c>HPD_TOOLGRAPH_EVAL_OUT</c>.
    /// A provider that cannot answer ends only that task (reported as a provider failure); the run goes on.
    /// </summary>
    [LiveEvalFact]
    public async Task LiveRun()
    {
        var settings = LiveEvalSettings.TryRead(System.Environment.GetEnvironmentVariable, out var reason)
            ?? throw new InvalidOperationException(reason);
        var results = await EvalLive.RunAsync(settings, (model, key, token) => GoogleAiClient.CreateAsync(model, key, token));

        Assert.Equal(EvalTasks.All.Count * EvalConfig.Both.Count, results.Count);
        Assert.True(File.Exists(Path.Combine(settings.OutputDirectory, EvalFiles.Report(settings.Model))));
    }
}

/// <summary>A fact that runs only when the live evaluation is configured: a live evaluation spends provider tokens.</summary>
internal sealed class LiveEvalFactAttribute : FactAttribute
{
    public LiveEvalFactAttribute()
    {
        if (LiveEvalSettings.TryRead(System.Environment.GetEnvironmentVariable, out var reason) is null)
            Skip = reason;
    }
}
