using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.ToolGraph;
using HPD.Graph.Core.Expressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// The acceptance matrix of 048 section 14 for the DSL and for execution, end to end: a plan is validated, compiled and run with a
/// fake invocation scope (the tools answer from a script) and Graph's real runtime. Rows (section 14):
/// <list type="bullet">
/// <item>DSL: every step kind; every field; operators, combinators, upstream and a registered function; defaults for order,
/// parallelism, joins, failure and output; references (whole value, text, escapes, bracketed names); computed conditions, pick and
/// value steps; the three pick forms; a repaired plan runs in its one surface form.</item>
/// <item>Plans: malformed, unknown tool, excluded function, cycle, invalid path, type mismatch, limit ceiling: nothing starts.</item>
/// <item>Execution: per-step, per-item and per-iteration admission; denial mid-plan; partial failure; fallback; side effects before
/// a failure; cancellation and timeout; parallel groups; termination from error tracking and from a permission rejection; a plan
/// longer than its steps' timeouts.</item>
/// <item>Interruption: an approval wait while independent steps continue; a plan that ends while a step waits cuts it ("plan ended while waiting for approval").</item>
/// <item>Data: a large result feeds a later step while only the selected output reaches the model.</item>
/// <item>Resume (6.7c): resume from a checkpoint with a step in doubt (<c>effect_unknown</c>); an approval wait while the process restarts.</item>
/// </list>
/// Not here (covered elsewhere or blocked): desktop coordination, inner retries by the retry middleware, the outer call in the
/// background (<c>ToolGraphBackgroundTests</c>), the whole resume matrix (<c>ToolGraphResumeTests</c>, <c>ToolGraphResumeDeadlineTests</c>,
/// <c>ToolGraphResumeRuntimeTests</c>), model evaluation and AOT.
/// </summary>
public sealed class ToolGraphAcceptanceTests
{
    private const string Open = """{"id":"open","call":"SearchIssues","args":{"query":"q"}}""";

    private sealed class NoActivation : IToolGraphActivation
    {
        public Task<IReadOnlyList<ActivationOutcome>> ActivateAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ActivationOutcome>>([]);
    }

    /// <summary>What a submitted plan came to: its plan errors (nothing ran), or its result.</summary>
    private sealed record Outcome(IReadOnlyList<ToolGraphPlanError> Errors, JsonElement? Result, FakePlanScope Scope, JsonElement? Corrected);

    private static async Task<Outcome> SubmitAsync(
        string steps, string tail = "", Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>>? answer = null,
        IToolGraphCatalog? catalog = null, ToolGraphRunOptions? options = null, bool runCorrected = false)
    {
        catalog ??= ToolGraphCompilerCatalog.Instance;
        options ??= new ToolGraphRunOptions();
        var scope = new FakePlanScope(answer ?? PlanRun.Default);
        var plan = ToolGraphCompilerHarness.Plan(steps, tail);
        var excluded = new HashSet<string>(ToolGraphPlanChecker.DefaultExcluded, StringComparer.Ordinal);
        var validation = await ToolGraphPlanValidator.ValidateAsync(plan, catalog, new NoActivation(), options.Compile.Config, excluded, CancellationToken.None, options.Compile.Registry);
        if (runCorrected && validation.Corrected is { } corrected)
            plan = corrected;
        else if (!validation.IsValid)
            return new Outcome(validation.Errors, null, scope, validation.Corrected);
        var run = await ToolGraphRun.RunAsync(plan, catalog, scope, options with { PlanId = "plan-1" });
        return new Outcome([], run.ToJson(), scope, validation.Corrected);
    }

    private static JsonElement Ran(Outcome outcome)
    {
        Assert.True(outcome.Result is not null, "the plan was rejected: " + string.Join("; ", outcome.Errors.Select(static e => $"{e.Code} at {e.Path}: {e.Message}")));
        return outcome.Result!.Value;
    }

    // ---- DSL ----

    [Fact(Timeout = 60_000)]
    public async Task EveryStepKind_RunsInOnePlan()
    {
        var outcome = await SubmitAsync(
            Open + ","
            + """{"id":"top","from":"${open.items}","take":2,"pick":["id","title"]},"""
            + """{"id":"due","value":{"add":["${open.total}",1]},"show":true},"""
            + """{"id":"grp","steps":[{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"}}]},"""
            + """{"id":"pick","choose":[{"when":{"equals":["${grp.status}","Succeeded"]},"steps":[{"id":"t","call":"GetTestResults","args":{"buildId":"b"},"show":["passed"]}]},{"otherwise":true,"steps":[{"id":"l","call":"GetBuildLogs","args":{"buildId":"b"}}]}]}""");
        var result = Ran(outcome);
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("4", PlanRun.Output(result, "due"));
        Assert.Equal(0, PlanRun.Step(result, "pick").GetProperty("branch").GetInt32());
        Assert.Equal("""{"passed":4}""", PlanRun.Output(result, "t"));
        Assert.Equal("skipped", PlanRun.Status(result, "l"));
    }

    [Fact(Timeout = 60_000)]
    public async Task EveryField_HasItsEffect()
    {
        var order = new ConcurrentQueue<string>();
        var outcome = await SubmitAsync(
            Open + ","
            + """{"id":"gate","call":"GetBuildStatus","args":{"buildId":"b"},"when":{"equals":["${open.total}",99]}},"""
            + """{"id":"first","call":"AddComment","args":{"id":"a","text":"t"}},"""
            + """{"id":"second","call":"AddComment","args":{"id":"b","text":"t"},"after":["first"],"timeout":"5s","onError":"continue"},"""
            + """{"id":"each","each":"${open.items}","as":"issue","maxConcurrency":2,"call":"GetBuildStatus","args":{"buildId":"${issue.id}"},"show":["status"]},"""
            + """{"id":"loop","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${loop.status}","Succeeded"]},"max":2,"delay":"10ms"}},"""
            + """{"id":"par","parallel":true,"steps":[{"id":"p1","call":"AddComment","args":{"id":"p1","text":"t"}},{"id":"p2","call":"AddComment","args":{"id":"p2","text":"t"}}]}""",
            answer: (call, token) => { order.Enqueue(call.Name + ":" + (call.Arguments!.ContainsKey("id") ? PlanRun.Text(call, "id") : "")); return PlanRun.Default(call, token); },
            tail: ",\"maxConcurrency\":3,\"timeout\":\"60s\"");
        var result = Ran(outcome);
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("condition_false", PlanRun.Reason(result, "gate"));
        Assert.Equal(3, PlanRun.Step(result, "each").GetProperty("iterations").GetProperty("count").GetInt32());
        Assert.Equal("until_held", PlanRun.Reason(result, "loop"));
        Assert.Equal(["AddComment:a", "AddComment:b"], order.Where(static o => o is "AddComment:a" or "AddComment:b"));
        Assert.Equal(2, outcome.Scope.Calls.Count(static c => c.Name == "AddComment" && PlanRun.Text(c, "id") is "p1" or "p2"));
    }

    [Fact(Timeout = 60_000)]
    public async Task Operators_Combinators_UpstreamAndARegisteredFunction_DecideWhichStepsRun()
    {
        var registry = ExpressionRegistry.Create([new ToolGraphSchemaTests.RiskAbove()]);
        var outcome = await SubmitAsync(
            Open + ","
            + """{"id":"ok","call":"GetBuildStatus","args":{"buildId":"b"}},"""
            + """{"id":"bad","call":"AddComment","args":{"id":"x","text":"t"},"onError":"continue"},"""
            + """{"id":"all","call":"GetTestResults","args":{"buildId":"1"},"when":{"all":[{"in":["${ok.status}",["Succeeded","Failed"]]},{"not":{"equals":["${open.total}",0]}}]}},"""
            + """{"id":"any","call":"GetTestResults","args":{"buildId":"2"},"when":{"any":[{"equals":["${open.total}",0]},{"matches":["${ok.status}","^succ",{"options":"ignoreCase"}]}]}},"""
            + """{"id":"computed","call":"GetTestResults","args":{"buildId":"3"},"when":{"gt":[{"add":["${open.total}",1]},3]}},"""
            + """{"id":"fn","call":"GetTestResults","args":{"buildId":"4"},"when":{"riskAbove":["${open.total}",7]}},"""
            + """{"id":"never","call":"GetTestResults","args":{"buildId":"5"},"when":{"between":["${open.total}",10,20]}}""",
            answer: (call, token) => call.Name == "AddComment" ? Task.FromResult(FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "boom")) : PlanRun.Default(call, token),
            options: new ToolGraphRunOptions { Compile = new ToolGraphCompileOptions { Registry = registry } });
        var result = Ran(outcome);
        Assert.Equal(["succeeded", "succeeded", "succeeded", "succeeded", "skipped"],
            new[] { "all", "any", "computed", "fn", "never" }.Select(id => PlanRun.Status(result, id)));
    }

    // upstream "allDone" after a source that failed under skipDependents: the step runs once the source is done (Graph counts a failed node as done).
    [Fact(Timeout = 60_000)]
    public async Task AnAllDoneUpstreamCondition_RunsAStepAfterAFailedSource()
    {
        var outcome = await SubmitAsync(
            """{"id":"a","call":"AddComment","args":{"id":"a","text":"t"}},{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"}},"""
            + """{"id":"c","call":"SearchIssues","args":{"query":"q"},"after":["a","b"],"when":{"upstream":"allDone"}}""",
            answer: PlanRun.FailOn("AddComment", "id", "a"));
        Assert.Equal("succeeded", PlanRun.Status(Ran(outcome), "c"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AnUpstreamCondition_RunsAStepAfterAFailedSource()
    {
        var outcome = await SubmitAsync(
            """{"id":"a","call":"AddComment","args":{"id":"a","text":"t"}},{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"}},"""
            + """{"id":"c","call":"SearchIssues","args":{"query":"q"},"after":["a","b"],"when":{"upstream":"oneSuccess"}}""",
            answer: PlanRun.FailOn("AddComment", "id", "a"));
        var result = Ran(outcome);
        Assert.Equal("failed", PlanRun.Status(result, "a"));
        Assert.True(PlanRun.Status(result, "c") == "succeeded", result.GetRawText());
    }

    [Fact(Timeout = 60_000)]
    public async Task Defaults_ReadsRunTogether_WritesRunInOrder_AFailedWriteSkipsLaterWrites_OnlyShowReturnsOutput()
    {
        var concurrency = new PlanRun.Concurrency(TimeSpan.FromMilliseconds(60));
        var reads = await SubmitAsync(
            """{"id":"r1","call":"SearchIssues","args":{"query":"x"}},{"id":"r2","call":"GetBuildStatus","args":{"buildId":"b"}},{"id":"r3","call":"GetTestResults","args":{"buildId":"b"}}""",
            answer: concurrency.Answer);
        Assert.Equal("completed", Ran(reads).GetProperty("status").GetString());
        Assert.Equal(3, concurrency.Max);
        // No show: the status only.
        Assert.False(PlanRun.Step(Ran(reads), "r1").TryGetProperty("output", out _));

        var writes = new PlanRun.Concurrency(TimeSpan.FromMilliseconds(40));
        var ordered = await SubmitAsync(
            """{"call":"AddComment","args":{"id":"1","text":"t"}},{"call":"AddComment","args":{"id":"2","text":"t"}},{"call":"AddComment","args":{"id":"3","text":"t"}}""", answer: writes.Answer);
        Assert.Equal(1, writes.Max);
        Assert.Equal(["1", "2", "3"], ordered.Scope.Calls.Select(static c => PlanRun.Text(c, "id")));

        var failing = await SubmitAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"t"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"t"}},{"id":"r","call":"SearchIssues","args":{"query":"q"}}""",
            answer: PlanRun.FailOn("AddComment", "id", "1"));
        var result = Ran(failing);
        Assert.Equal("partial", result.GetProperty("status").GetString());
        Assert.Equal("dependency_failed", PlanRun.Reason(result, "w2"));
        Assert.Equal("succeeded", PlanRun.Status(result, "r"));
    }

    [Fact(Timeout = 60_000)]
    public async Task References_WholeValueTextEscapesAndBracketedNames()
    {
        var outcome = await SubmitAsync(
            Open + ","
            + """{"id":"o","value":{"literal":{"content-type":"text/x","n":2}}},"""
            + """{"call":"SetLabels","args":{"id":"${open.items.0.id} of ${open.total} costs $${5} ${o[\"content-type\"]}","labels":"${open.items.0.labels}","priority":"${o.n}"}}""");
        var result = Ran(outcome);
        Assert.Equal("completed", result.GetProperty("status").GetString());
        var set = outcome.Scope.Calls.Last();
        Assert.Equal("i1 of 3 costs ${5} text/x", PlanRun.Text(set, "id"));
        Assert.Equal("""["bug"]""", ((JsonElement)set.Arguments!["labels"]!).GetRawText());
        Assert.Equal(JsonValueKind.Number, ((JsonElement)set.Arguments!["priority"]!).ValueKind);
    }

    [Fact(Timeout = 60_000)]
    public async Task ComputedPickFields_ValueSteps_AndTheThreePickForms()
    {
        var outcome = await SubmitAsync(
            Open + ","
            + """{"id":"keep","from":"${open.items}","take":1,"pick":["id","title"],"show":true},"""
            + """{"id":"one","from":"${open.items}","pick":"id","show":true},"""
            + """{"id":"renamed","from":"${open.items}","take":1,"pick":{"name":"title","upper":{"upper":["${item.title}"]}},"show":true},"""
            + """{"id":"calc","value":{"mul":[{"add":["${open.total}",1]},2]},"show":true}""");
        var result = Ran(outcome);
        Assert.Equal("""[{"id":"i1","title":"Login"}]""", PlanRun.Output(result, "keep"));
        Assert.Equal("""["i1","i2","i3"]""", PlanRun.Output(result, "one"));
        Assert.Equal("""[{"name":"Login","upper":"LOGIN"}]""", PlanRun.Output(result, "renamed"));
        Assert.Equal("8", PlanRun.Output(result, "calc"));
    }

    [Fact(Timeout = 60_000)]
    public async Task ARepairedPlan_IsCorrectedInTheOneSurfaceForm_AndTheCorrectionRuns()
    {
        const string Sloppy = """{"id":"build","tool":"GetBuildStatus","arguments":{"buildId":"b"}},{"tool":"GetTestResults","if":{"build.status":{"equals":"Succeeded"}},"arguments":{"buildId":"b"}}""";
        var rejected = await SubmitAsync(Sloppy);
        Assert.NotEmpty(rejected.Errors);
        Assert.NotNull(rejected.Corrected);
        Assert.Empty(rejected.Scope.Calls);

        var corrected = await SubmitAsync(Sloppy, runCorrected: true);
        var result = Ran(corrected);
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal(["GetBuildStatus", "GetTestResults"], corrected.Scope.Calls.Select(static c => c.Name));
    }

    // ---- plans: nothing starts ----

    [Theory(Timeout = 60_000)]
    [InlineData("""{"call":"NoSuchTool","args":{}}""", "unknown_tool")]
    [InlineData("""{"id":"x","call":"AddComment","args":{"id":"${y.id}","text":"t"}},{"id":"y","call":"AddComment","args":{"id":"${x.id}","text":"t"}}""", "dependency_cycle")]
    [InlineData("""{"id":"open","call":"SearchIssues","args":{"query":"q"}},{"call":"AddComment","args":{"id":"${open.items.0.idd}","text":"t"}}""", "invalid_path")]
    [InlineData("""{"id":"open","call":"SearchIssues","args":{"query":"q"}},{"call":"AddComment","args":{"id":"x","text":"t"},"when":{"gt":["${open.items}",1]}}""", "type_mismatch")]
    [InlineData("""{"call":"execute_tool_graph","args":{"steps":"[]"}}""", "excluded_tool")]
    public async Task AnInvalidPlan_StartsNoStep(string steps, string code)
    {
        var outcome = await SubmitAsync(steps, catalog: ToolGraphTestCatalog.Instance);
        Assert.True(outcome.Errors.Any(error => error.Code == code), string.Join("; ", outcome.Errors.Select(static e => $"{e.Code} at {e.Path}: {e.Message}")));
        Assert.Null(outcome.Result);
        Assert.Empty(outcome.Scope.Groups);
    }

    [Fact(Timeout = 60_000)]
    public async Task APlanAboveTheHostCeilings_StartsNoStep()
    {
        var outcome = await SubmitAsync(Open, tail: ",\"maxConcurrency\":99,\"timeout\":\"3h\"");
        Assert.NotEmpty(outcome.Errors);
        Assert.Empty(outcome.Scope.Groups);
    }

    // ---- execution ----

    [Fact(Timeout = 60_000)]
    public async Task EveryStepItemAndIteration_IsItsOwnAdmissionWithItsIdentity()
    {
        var polls = 0;
        var outcome = await SubmitAsync(
            Open + ","
            + """{"id":"each","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}},"""
            + """{"id":"poll","call":"GetTestResults","args":{"buildId":"b"},"repeat":{"until":{"gt":["${poll.passed}",2]},"max":4}}""",
            answer: (call, token) => call.Name == "GetTestResults"
                ? Task.FromResult(FakePlanScope.Ok(call, $$"""{"passed":{{Interlocked.Increment(ref polls)}},"failed":0}"""))
                : PlanRun.Default(call, token));
        Ran(outcome);
        var links = outcome.Scope.Groups.SelectMany(static g => g.Links!).Select(static l => l!).ToList();
        Assert.Equal(1, links.Count(static l => l.StepId == "open"));
        Assert.Equal(["0", "1", "2"], links.Where(static l => l.StepId == "each").Select(static l => l.ItemId!).Order());
        Assert.Equal([0, 1, 2], links.Where(static l => l.StepId == "poll").Select(static l => l.Attempt).Order());
        Assert.All(links, static l => Assert.Equal("plan-1", l.PlanId));
    }

    [Fact(Timeout = 60_000)]
    public async Task SideEffectsBeforeAFailure_Stay_AndAreReported()
    {
        var outcome = await SubmitAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"t"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"t"}},{"id":"w3","call":"AddComment","args":{"id":"3","text":"t"}}""",
            answer: PlanRun.FailOn("AddComment", "id", "2"));
        var result = Ran(outcome);
        Assert.Equal("partial", result.GetProperty("status").GetString());
        Assert.Equal(["succeeded", "failed", "skipped"], new[] { "w1", "w2", "w3" }.Select(id => PlanRun.Status(result, id)));
        Assert.Equal(["1", "2"], outcome.Scope.Calls.Select(static c => PlanRun.Text(c, "id")));
    }

    [Fact(Timeout = 60_000)]
    public async Task AParallelGroup_RunsItsWritesTogether_AndAPlainGroupInOrder()
    {
        var together = new PlanRun.Concurrency(TimeSpan.FromMilliseconds(80));
        await SubmitAsync("""{"parallel":true,"steps":[{"call":"AddComment","args":{"id":"1","text":"t"}},{"call":"AddComment","args":{"id":"2","text":"t"}},{"call":"AddComment","args":{"id":"3","text":"t"}}]}""", answer: together.Answer);
        Assert.Equal(3, together.Max);

        var alone = new PlanRun.Concurrency(TimeSpan.FromMilliseconds(40));
        await SubmitAsync("""{"steps":[{"call":"AddComment","args":{"id":"1","text":"t"}},{"call":"AddComment","args":{"id":"2","text":"t"}}]}""", answer: alone.Answer);
        Assert.Equal(1, alone.Max);
    }

    [Fact(Timeout = 60_000)]
    public async Task ATerminationFromErrorTracking_AndFromAPermissionRejection_EndThePlanMidway()
    {
        var calls = 0;
        // Error tracking reaches its limit after the first call: the host's IsTerminated is true before the next step starts.
        var tracked = await SubmitAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"t"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"t"}}""",
            options: new ToolGraphRunOptions { IsTerminated = () => Volatile.Read(ref calls) > 0 },
            answer: (call, token) => { Interlocked.Increment(ref calls); return PlanRun.Default(call, token); });
        var result = Ran(tracked);
        Assert.Equal("succeeded", PlanRun.Status(result, "w1"));
        Assert.Equal("not_run", PlanRun.Status(result, "w2"));

        // A rejected permission interrupts the turn: the step fails, the rest is not run and the plan is cancelled.
        var rejected = await SubmitAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"t"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"t"}}""",
            answer: (call, _) => Task.FromResult(FakePlanScope.Fail(call, FunctionInvocationOutcome.Interrupted("permission_rejected"), "rejected")));
        var interrupted = Ran(rejected);
        Assert.Equal("cancelled", interrupted.GetProperty("status").GetString());
        Assert.Equal("interrupted", interrupted.GetProperty("reason").GetString());
        Assert.Equal("not_run", PlanRun.Status(interrupted, "w2"));
    }

    [Fact(Timeout = 60_000)]
    public async Task APlan_CanRunLongerThanTheTimeoutOfEachOfItsSteps()
    {
        var outcome = await SubmitAsync(
            """{"id":"a","call":"GetBuildStatus","args":{"buildId":"1"},"timeout":"1s"},{"id":"b","call":"GetBuildStatus","args":{"buildId":"2"},"timeout":"1s","after":["a"]},{"id":"c","call":"GetBuildStatus","args":{"buildId":"3"},"timeout":"1s","after":["b"]}""",
            answer: async (call, token) => { await Task.Delay(500, token); return await PlanRun.Default(call, token); });
        Assert.Equal("completed", Ran(outcome).GetProperty("status").GetString());
    }

    // ---- interruption ----

    [Fact(Timeout = 60_000)]
    public async Task AnApprovalWait_DoesNotStopIndependentStepsFromRunning()
    {
        var approval = new TaskCompletionSource();
        var independentRan = new TaskCompletionSource();
        var task = SubmitAsync(
            """{"id":"needs","call":"AddComment","args":{"id":"1","text":"t"}},{"id":"free","call":"GetBuildStatus","args":{"buildId":"b"}}""",
            answer: async (call, token) =>
            {
                if (call.Name == "AddComment")
                {
                    await approval.Task.WaitAsync(token);
                }
                else
                {
                    independentRan.TrySetResult();
                }
                return await PlanRun.Default(call, token);
            });
        // The independent call runs while the other waits for its answer.
        await independentRan.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(task.IsCompleted);
        approval.SetResult();
        var result = Ran(await task);
        Assert.Equal("completed", result.GetProperty("status").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task APlanThatEndsWhileAStepWaitsForAnApproval_ReportsTheStepAsCutWithThatReason()
    {
        var clock = new PlanClock();
        FakePlanScope scope = null!;
        scope = new FakePlanScope(async (call, token) =>
        {
            await using var wait = await scope.Waits.EnterAsync("plan-1", call.CallId);
            clock.Advance(TimeSpan.FromSeconds(1)); // the plan's time runs out while the step waits
            await Task.Delay(Timeout.Infinite, wait!.Token);
            return await PlanRun.Default(call, token);
        });
        var plan = ToolGraphCompilerHarness.Plan("""{"id":"needs","call":"AddComment","args":{"id":"1","text":"t"}}""", ",\"timeout\":\"1s\"");

        var result = (await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope,
            new ToolGraphRunOptions { PlanId = "plan-1", Time = clock, Compile = new ToolGraphCompileOptions { Config = new ToolGraphSettings { CountApprovalWaits = true } } })).ToJson();

        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        var step = PlanRun.Step(result, "needs");
        Assert.Equal("failed", step.GetProperty("status").GetString());
        Assert.Equal("timeout", step.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("plan ended while waiting for approval", step.GetProperty("error").GetProperty("message").GetString());
    }

    // ---- data ----

    [Fact(Timeout = 60_000)]
    public async Task ALargeResult_FeedsALaterStep_WhileOnlyTheSelectedOutputIsReturned()
    {
        var big = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 3000).Select(static i => $$"""{"id":"i{{i}}","title":"{{new string('x', 40)}}","labels":[]}""")) + "],\"total\":3000}";
        var outcome = await SubmitAsync(
            Open + ","
            + """{"id":"n","from":"${open.items}","filter":{"equals":["${item.id}","i2999"]},"pick":"id"},"""
            + """{"call":"AddComment","args":{"id":"${n.0}","text":"of ${open.total}"},"show":["id"]}""",
            answer: (call, token) => call.Name == "SearchIssues" ? Task.FromResult(FakePlanScope.Ok(call, big)) : PlanRun.Default(call, token));
        var result = Ran(outcome);
        Assert.True(outcome.Scope.Calls.Any(static c => c.Name == "AddComment"), result.GetRawText());
        Assert.Equal("i2999", PlanRun.Text(outcome.Scope.Calls.Last(), "id"));
        Assert.Equal("of 3000", PlanRun.Text(outcome.Scope.Calls.Last(), "text"));
        // The 3000 items never reach the model: the result is a few lines of statuses.
        Assert.True(result.GetRawText().Length < 2000, result.GetRawText().Length.ToString());
    }

    // ---- resume (6.7c) ----

    [Fact(Timeout = 60_000)]
    public async Task ResumeFromACheckpoint_DoesNotRunSettledStepsAgain_AndAStepInDoubtIsEffectUnknown()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(
            Open + ","
            + """{"id":"w","call":"AddComment","args":{"id":"1","text":"t"},"after":["open"]},"""
            + """{"id":"x","call":"SetLabels","args":{"id":"2","labels":["a"]},"after":["w"]},"""
            + """{"id":"after","call":"SearchIssues","args":{"query":"z"},"after":["x"]}""",
            world.Answer((call, token) => call.Name == "SetLabels" ? hold.Wait(token) : Task.CompletedTask), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        // Settled before the stop: not run again. In doubt (its tool is not idempotent): not run again, and said so. After it: skipped.
        Assert.Equal(["SearchIssues", "AddComment:1", "SetLabels:2"], world.Executions.ToArray());
        Assert.Equal("succeeded", PlanRun.Status(result, "w"));
        Assert.Equal("effect_unknown", PlanRun.Status(result, "x"));
        Assert.Equal("effect_unknown", PlanRun.Reason(result, "x"));
        Assert.Equal("skipped", PlanRun.Status(result, "after"));
        Assert.Equal("dependency_failed", PlanRun.Reason(result, "after"));
        Assert.Equal("partial", result.GetProperty("status").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task AnApprovalWaitWhileTheProcessRestarts_IsAskedAgain_AndTheStepThatNeverStartedRuns()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        // The step waits for its approval (its body has not started); the process stops in the wait.
        var first = world.StartAsync(
            """{"id":"a","call":"AddComment","args":{"id":"1","text":"t"}},{"id":"b","call":"SearchIssues","args":{"query":"z"},"after":["a"]}""",
            world.Answer(),
            crash: crash.Token,
            scope: scope =>
            {
                scope.AutoStartBodies = false;
                scope.Before = async (call, token) =>
                {
                    await using (await scope.Waits.EnterAsync("plan-1"))
                        await hold.Wait(token);
                };
            });
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);
        Assert.Empty(world.Executions);

        // After the restart the call is made again and asks for its approval again; this time it is given, and the plan carries on.
        var asked = 0;
        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(), scope: scope => scope.Before = async (call, _) =>
        {
            if (call.Name != "AddComment")
                return;
            Interlocked.Increment(ref asked);
            await using (await scope.Waits.EnterAsync("plan-1")) { }
        }))).ToJson();

        Assert.Equal(1, asked);
        Assert.Equal(["AddComment:1", "SearchIssues"], world.Executions.ToArray());
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("succeeded", PlanRun.Status(result, "a"));
    }
}
