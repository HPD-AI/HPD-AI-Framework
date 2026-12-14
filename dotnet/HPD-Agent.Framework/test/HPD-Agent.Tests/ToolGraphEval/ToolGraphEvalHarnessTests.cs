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

        Assert.Contains("| Config | Tasks | Passed |", markdown);
        Assert.Contains("| diagram + minimal schema | 3 | 3 | 0 |", markdown);
        Assert.Contains("| diagram + full schema | 3 | 3 | 0 |", markdown);
        Assert.Contains("| parallel-reads | diagram + full schema | pass |", markdown);
    }

    /// <summary>
    /// The live run. Skipped unless <c>HPD_TOOLGRAPH_EVAL_LIVE=1</c> and a client is supplied: set <see cref="LiveClient"/> in a local
    /// partial of this class (an <see cref="IChatClient"/> for the provider and model to evaluate) and run
    /// <c>dotnet test --filter LiveRun</c>. It writes the markdown report to <c>HPD_TOOLGRAPH_EVAL_OUT</c> (default: the current
    /// directory, <c>toolgraph-eval.md</c>) and the recorded turns of every run next to it, which replay offline.
    /// </summary>
    [LiveEvalFact]
    public async Task LiveRun()
    {
        var results = await ToolGraphEvalRunner.RunAsync(
            EvalTasks.All, EvalConfig.Both,
            (_, _) => LiveClient?.Invoke() ?? throw new InvalidOperationException("Set ToolGraphEvalHarnessTests.LiveClient to create the client under test."));
        var directory = System.Environment.GetEnvironmentVariable("HPD_TOOLGRAPH_EVAL_OUT") ?? Directory.GetCurrentDirectory();
        await File.WriteAllTextAsync(Path.Combine(directory, "toolgraph-eval.md"), EvalReport.ToMarkdown(results));
        await File.WriteAllTextAsync(Path.Combine(directory, "toolgraph-eval-recorded.json"), JsonSerializer.Serialize(results.Select(static r => new { r.TaskId, r.Config, r.Turns })));
    }

    /// <summary>Creates the client of a live run; null until a developer sets it.</summary>
    public static Func<IChatClient>? LiveClient { get; set; }
}

/// <summary>A fact that runs only when <c>HPD_TOOLGRAPH_EVAL_LIVE=1</c>: a live evaluation spends provider tokens.</summary>
internal sealed class LiveEvalFactAttribute : FactAttribute
{
    public LiveEvalFactAttribute()
    {
        if (System.Environment.GetEnvironmentVariable("HPD_TOOLGRAPH_EVAL_LIVE") != "1")
            Skip = "Live ToolGraph evaluation: set HPD_TOOLGRAPH_EVAL_LIVE=1 and ToolGraphEvalHarnessTests.LiveClient.";
    }
}
