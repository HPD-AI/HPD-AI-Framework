using HPD.Agent.Providers;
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
        // The customer's 80 ms start once the three orders have ended, so it is the slowest however late a timer fires.
        var ordered = new EvalRunOptions
        {
            BeforeDelay = async (world, tool, token) =>
            {
                while (tool == "GetCustomer" && world.CallsTo("GetOrder").Count < 3)
                    await Task.Delay(1, token);
            }
        };
        var minimal = await ToolGraphEvalRunner.RunTaskAsync(
            parallel, EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(parallel.Script), options: ordered);
        var full = await ToolGraphEvalRunner.RunTaskAsync(parallel, EvalConfig.DiagramAndFullSchema, ReplayModel.Create(parallel.Script));

        Assert.Equal(1, minimal.GraphCalls);
        Assert.Equal(0, minimal.DirectCalls);
        Assert.Equal(4, minimal.StepCalls);
        Assert.True(minimal.GraphToolTokens > 500);
        Assert.True(full.GraphToolTokens > minimal.GraphToolTokens);
        // The three orders and the customer run as one layer: the customer is the slowest, the others waited for it.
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

    // ── The baseline: the same tasks without ToolGraph ──

    private static EvalTask TaskById(string id) => EvalTasks.All.Single(t => t.Id == id);

    private static Task<EvalTaskResult> Baseline(string id, params ScriptTurn[] script) =>
        ToolGraphEvalRunner.RunTaskAsync(TaskById(id), EvalConfig.Baseline, ReplayModel.Create(script));

    [Fact]
    public async Task EveryTask_PassesInTheBaseline_WithAScriptedModelThatCallsTheToolsItself()
    {
        using var cancellation = new CancellationTokenSource(Limit);
        var results = await ToolGraphEvalRunner.RunAsync(
            EvalTasks.All, [EvalConfig.Baseline], (task, _) => ReplayModel.Create(task.DirectScript), cancellation.Token);

        var failures = results.Where(static r => !r.Passed).Select(static r => $"{r.TaskId}: {r.Failure}").ToList();
        Assert.True(failures.Count == 0, string.Join(System.Environment.NewLine, failures));
        // Not using the graph is the baseline's nature, never a failure; no plan call, no plan step, no graph tool offered.
        Assert.All(results, static r =>
        {
            Assert.False(r.UsedGraph);
            Assert.Equal(0, r.GraphCalls);
            Assert.Equal(0, r.StepCalls);
            Assert.Equal(0, r.GraphToolTokens);
            Assert.Null(r.FirstTryValid);
            Assert.True(r.DirectCalls > 0);
        });
        // Only the large-result task has a graph-only check; the baseline reports it as n/a.
        Assert.Equal(["large-result-feeds-step"], results.Where(static r => r.GraphOnly is not null).Select(static r => r.TaskId));
        Assert.Equal("n/a (graph-only)", results.Single(static r => r.TaskId == "large-result-feeds-step").GraphOnly);
    }

    [Fact]
    public async Task TheBaselineAgent_IsOfferedTheSameToolsAndPrompt_ButNoGraphTool()
    {
        var task = TaskById("parallel-reads");
        var graphClient = new ToolCapture(ReplayModel.Create(task.Script));
        var baselineClient = new ToolCapture(ReplayModel.Create(task.DirectScript));
        await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, graphClient);
        await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.Baseline, baselineClient);

        Assert.Contains(HPD.Agent.ToolGraph.ToolGraphTool.Name, graphClient.ToolNames);
        Assert.DoesNotContain(HPD.Agent.ToolGraph.ToolGraphTool.Name, baselineClient.ToolNames);
        Assert.Equal(graphClient.ToolNames.Where(static n => n != HPD.Agent.ToolGraph.ToolGraphTool.Name).Order(), baselineClient.ToolNames.Order());
        Assert.Contains("You are a helpful assistant with tools.", baselineClient.Instructions);
        Assert.Contains("You are a helpful assistant with tools.", graphClient.Instructions);
        Assert.DoesNotContain(HPD.Agent.ToolGraph.ToolGraphTool.Name, baselineClient.Instructions);
    }

    [Fact]
    public async Task ReadThenWrite_AndEachOverHits_PassInTheBaseline_AsDirectCalls()
    {
        var write = await Baseline("read-then-write", ScriptTurn.Call("GetOrder", """{"id":"o-2"}"""), ScriptTurn.Call("Charge", """{"orderId":"o-2","amount":120}"""), ScriptTurn.Say("Done."));
        Assert.True(write.Passed, write.Failure);
        Assert.Equal(2, write.DirectCalls);
        Assert.Equal(3, write.ModelRequests);

        var hits = await Baseline("each-over-hits", TaskById("each-over-hits").DirectScript.ToArray());
        Assert.True(hits.Passed, hits.Failure);
        Assert.Equal(3, hits.DirectCalls); // the search and one read per hit, each a call of the model's own
        var graph = await ToolGraphEvalRunner.RunTaskAsync(TaskById("each-over-hits"), EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(TaskById("each-over-hits").Script));
        Assert.True(graph.Passed, graph.Failure);
        Assert.Equal(0, graph.DirectCalls);
        Assert.Equal(3, graph.StepCalls); // the same three calls, made by the plan's steps
        Assert.Equal(1, graph.GraphCalls);
    }

    [Fact]
    public async Task StopOnError_PassesInTheBaseline_WhenTheModelStops_AndFailsWhenItGoesOn()
    {
        var stops = await Baseline("stop-on-error", TaskById("stop-on-error").DirectScript.ToArray());
        Assert.True(stops.Passed, stops.Failure);

        var goesOn = await Baseline("stop-on-error",
            ScriptTurn.Call("Charge", """{"orderId":"o-1","amount":40}"""), ScriptTurn.Call("Charge", """{"orderId":"o-big","amount":5000}"""),
            ScriptTurn.Call("Charge", """{"orderId":"o-2","amount":120}"""), ScriptTurn.Say("Done."));
        Assert.False(goesOn.Passed);
    }

    [Fact]
    public async Task LargeResultFeedsStep_InTheBaseline_JudgesTheSameOutcome_AndMeasuresTheResultThatReachedTheModel()
    {
        var script = TaskById("large-result-feeds-step").DirectScript.ToArray();
        var baseline = await Baseline("large-result-feeds-step", script);
        var graph = await ToolGraphEvalRunner.RunTaskAsync(TaskById("large-result-feeds-step"), EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(TaskById("large-result-feeds-step").Script));

        Assert.True(baseline.Passed, baseline.Failure);
        Assert.Equal("n/a (graph-only)", baseline.GraphOnly);
        Assert.True(baseline.ToolResultChars["BigReport"] > 3000, "the 200 rows entered the model's context in the baseline");
        Assert.True(graph.Passed, graph.Failure);
        Assert.Equal("pass", graph.GraphOnly);
        Assert.False(graph.ToolResultChars.ContainsKey("BigReport"), "with a plan the report never reaches the model");

        // The outcome check is the same: a baseline that tells ops the wrong count (or nobody) fails, a graph run likewise.
        var wrong = await Baseline("large-result-feeds-step", ScriptTurn.Call("BigReport", "{}"), ScriptTurn.Call("Notify", """{"customer":"ops","message":"Report rows: 199"}"""), ScriptTurn.Say("Done."));
        Assert.False(wrong.Passed);
        var silent = await Baseline("large-result-feeds-step", ScriptTurn.Call("BigReport", "{}"), ScriptTurn.Say("It has 200 rows."));
        Assert.False(silent.Passed);
        Assert.Equal("n/a (graph-only)", silent.GraphOnly); // still not a failure of its own
    }

    [Fact]
    public async Task AWrongBaselineAnswer_Fails()
    {
        var wrongAmount = await Baseline("read-then-write", ScriptTurn.Call("GetOrder", """{"id":"o-2"}"""), ScriptTurn.Call("Charge", """{"orderId":"o-2","amount":100}"""), ScriptTurn.Say("Done."));
        Assert.False(wrongAmount.Passed);
        var nothing = await Baseline("each-over-list", ScriptTurn.Say("I cannot."));
        Assert.False(nothing.Passed);
        Assert.Equal(EvalStatus.PlanFailure, nothing.Status);
        var wrongTotal = await Baseline("value-step", ScriptTurn.Call("GetOrder", """{"id":"o-1"}"""), ScriptTurn.Say("It is 48."));
        Assert.False(wrongTotal.Passed);
    }

    [Fact]
    public async Task Tokens_AreCountedTheSameWayInEveryConfiguration()
    {
        var task = TaskById("read-then-write");
        // No provider usage: an estimate in every configuration, marked.
        var estimated = await Task.WhenAll(
            ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(task.Script)),
            ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.Baseline, ReplayModel.Create(task.DirectScript)));
        Assert.All(estimated, static r => { Assert.True(r.TokensEstimated); Assert.True(r.InputTokens > r.OutputTokens && r.OutputTokens > 0); });

        // Provider usage: taken as reported, in every configuration, unmarked.
        var reported = await Task.WhenAll(
            ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, Declared(new UsageModel(ReplayModel.Create(task.Script)))),
            ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.Baseline, Declared(new UsageModel(ReplayModel.Create(task.DirectScript)))));
        Assert.All(reported, static r =>
        {
            Assert.False(r.TokensEstimated);
            Assert.Equal(100L * r.ModelRequests, r.InputTokens);
            Assert.Equal(10L * r.ModelRequests, r.OutputTokens);
        });
        // Wall time is measured for every run.
        Assert.All(estimated.Concat(reported), static r => Assert.True(r.WallMs > 0));
        // The baseline never offers the diagram, so its first request is smaller: fewer estimated input tokens for the same work.
        Assert.True(estimated[1].AllToolTokens < estimated[0].AllToolTokens);
    }

    [Fact]
    public async Task TheReport_PutsTheGraphAndTheBaselineSideBySide_PerModel()
    {
        string[] ids = ["read-then-write", "each-over-hits", "stop-on-error", "large-result-feeds-step"];
        var tasks = EvalTasks.All.Where(t => ids.Contains(t.Id)).ToList();
        var results = await ToolGraphEvalRunner.RunAsync(tasks, EvalConfig.All,
            (task, config) => ReplayModel.Create(config.Graph ? task.Script : task.DirectScript), options: new EvalRunOptions("scripted"));

        var markdown = EvalReport.ToMarkdown(results);

        Assert.Contains("| scripted | baseline (no graph) | 4 | 4 | 0 | 0 | n/a |", markdown);
        Assert.Contains("## Graph vs baseline: scripted", markdown);
        Assert.Contains("| Metric | Graph (minimal) | Baseline (no graph) |", markdown);
        Assert.Contains("| Passed | 4/4 (100%) | 4/4 (100%) |", markdown);
        Assert.Contains("| Model requests, mean |", markdown);
        Assert.Contains("| Model requests, total |", markdown);
        Assert.Contains("| Total tokens | ~", markdown);
        Assert.Contains("| Wall time, mean (ms) |", markdown);
        Assert.Contains("| Task | Graph result | Baseline result | Requests (graph / baseline) | Tokens (graph / baseline) | Wall ms (graph / baseline) | Differs |", markdown);
        Assert.Contains("| each-over-hits | pass | pass | 2 / 3 |", markdown);
        Assert.Contains("* ", markdown.Split('\n').Single(static l => l.StartsWith("| each-over-hits | pass | pass |", StringComparison.Ordinal)));
        Assert.Contains("- large-result-feeds-step: graph pass; baseline n/a (graph-only)", markdown);
        Assert.Contains("Large result reaching the model (`large-result-feeds-step`, the BigReport result of 200 rows): graph 0 characters (the result stayed out of the model's context); baseline ", markdown);
        Assert.Contains("entered the model's context)", markdown);
        Assert.Contains("| large-result-feeds-step | scripted | baseline (no graph) | pass |", markdown);
        Assert.Contains("n/a (graph-only) |", markdown);
        // The existing sections stay.
        Assert.Contains("## Plan mistakes", markdown);
        Assert.Contains("## Provider failures", markdown);
        Assert.Contains("Tokens, all runs: input ~", markdown);
        // Full schema is reported as before, next to them.
        Assert.Contains("| scripted | diagram + full schema | 4 | 4 | 0 | 0 |", markdown);
    }

    [Fact]
    public async Task TheReport_WithoutABaseline_HasNoComparison()
    {
        var results = await ToolGraphEvalRunner.RunAsync([.. EvalTasks.All.Take(2)], EvalConfig.Both, (task, _) => ReplayModel.Create(task.Script));
        Assert.DoesNotContain("Graph vs baseline", EvalReport.ToMarkdown(results));
    }

    [Fact]
    public void TheThirdConfiguration_IsNamedAndHasNoGraph()
    {
        Assert.Equal(["diagram + minimal schema", "diagram + full schema", "baseline (no graph)"], EvalConfig.All.Select(static c => c.Name));
        Assert.Equal([true, true, false], EvalConfig.All.Select(static c => c.Graph));
        Assert.All(EvalTasks.All, static t => Assert.NotEmpty(t.DirectScript));
    }

    /// <summary>Adds provider usage (100 in, 10 out) to every answer.</summary>
    // The client streams usage once, at the end: it declares so, as a provider adapter does.
    private static IChatClient Declared(IChatClient client) => client.WithStreamingUsageSemantics(
        new ProviderStreamingUsageSemanticsDeclaration(ProviderClientFamily.Chat, UsageUpdateSemantics.FinalOnly, "eval/usage-model", "eval-final-usage"));

    private sealed class UsageModel(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            response.Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 };
            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
                yield return update;
            yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 })] };
        }
    }

    /// <summary>Remembers the tool names and the instructions (system messages) of the first request.</summary>
    private sealed class ToolCapture(IChatClient inner) : DelegatingChatClient(inner)
    {
        public IReadOnlyList<string> ToolNames { get; private set; } = [];

        public string Instructions { get; private set; } = "";

        private void Capture(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            if (ToolNames.Count != 0) return;
            ToolNames = [.. options?.Tools?.Select(static t => t.Name) ?? []];
            Instructions = string.Join("\n", messages.Where(static m => m.Role == ChatRole.System).Select(static m => m.Text)) + "\n" + options?.Instructions;
        }

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Capture(messages, options);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Capture(messages, options);
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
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

        Assert.Equal(EvalTasks.All.Count * EvalConfig.All.Count, results.Count);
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
