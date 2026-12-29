using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>Runs checked plans against a fake invocation scope (the tools answer from a script) with the real Graph runtime.</summary>
internal static class PlanRun
{
    public const string Issues = """{"items":[{"id":"i1","title":"Login","labels":["bug"]},{"id":"i2","title":"Logout","labels":[]},{"id":"i3","title":"Crash","labels":["bug"]}],"total":3}""";

    public static Task<ToolInvocationResult> Default(FunctionCallContent call, CancellationToken _) => Task.FromResult(call.Name switch
    {
        "SearchIssues" => FakePlanScope.Ok(call, Issues),
        "GetBuildStatus" or "GetBuildStatusSafe" => FakePlanScope.Ok(call, """{"status":"Succeeded","url":"u"}"""),
        "GetTestResults" => FakePlanScope.Ok(call, """{"passed":4,"failed":1}"""),
        "GetBuildLogs" => FakePlanScope.Ok(call, """{"text":"log"}"""),
        _ => FakePlanScope.Ok(call, $$"""{"id":"{{Text(call, call.Arguments!.ContainsKey("id") ? "id" : "message")}}"}""")
    });

    public static string Text(FunctionCallContent call, string name) => call.Arguments![name] is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString()! : call.Arguments[name]?.ToString() ?? "";

    /// <summary>Fails the calls of a tool whose argument has one of these values.</summary>
    public static Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> FailOn(
        string tool, string argument, params string[] values) =>
        (call, token) => call.Name == tool && call.Arguments!.ContainsKey(argument) && values.Contains(Text(call, argument))
            ? Task.FromResult(FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "boom " + Text(call, argument)))
            : Default(call, token);

    public static async Task<(JsonElement Result, FakePlanScope Scope)> RunAsync(
        string steps, Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>>? answer = null, string tail = "",
        ToolGraphRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (run, scope) = await RunRawAsync(steps, answer, tail, options, cancellationToken);
        return (run.ToJson(), scope);
    }

    public static async Task<(ToolGraphRunResult Result, FakePlanScope Scope)> RunRawAsync(
        string steps, Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>>? answer = null, string tail = "",
        ToolGraphRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        var scope = new FakePlanScope(answer ?? Default);
        var plan = ToolGraphCompilerHarness.Plan(steps, tail);
        var errors = ToolGraphPlanChecker.Check(plan, ToolGraphCompilerCatalog.Instance, options?.Compile.Config ?? new ToolGraphSettings(), ToolGraphPlanChecker.DefaultExcluded);
        Assert.True(errors.Count == 0, string.Join("; ", errors.Select(static e => $"{e.Path}: {e.Message}")));
        var result = await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope, (options ?? new ToolGraphRunOptions()) with { PlanId = "plan-1" }, cancellationToken);
        return (result, scope);
    }

    public static JsonElement Step(JsonElement result, string idOrPath) =>
        result.GetProperty("steps").EnumerateArray().First(step =>
            step.TryGetProperty("id", out var id) ? id.GetString() == idOrPath
            : step.TryGetProperty("path", out var path) ? path.GetString() == idOrPath
            : $"steps[{step.GetProperty("index").GetInt32()}]" == idOrPath);

    public static string Status(JsonElement result, string step) => Step(result, step).GetProperty("status").GetString()!;

    public static string? Reason(JsonElement result, string step) => Step(result, step).TryGetProperty("reason", out var reason) ? reason.GetString() : null;

    public static string? Code(JsonElement result, string step) =>
        Step(result, step).TryGetProperty("error", out var error) ? error.GetProperty("code").GetString() : null;

    public static string Output(JsonElement result, string step) => Step(result, step).GetProperty("output").GetRawText();

    public static IEnumerable<string> Failed(JsonElement result, string step) =>
        Step(result, step).GetProperty("iterations").GetProperty("failed").EnumerateArray().Select(static e => e.GetInt32().ToString());

    /// <summary>Wraps an answer so the calls in flight at once are counted.</summary>
    public sealed class Concurrency(TimeSpan hold)
    {
        private int _now;
        public int Max { get; private set; }

        public async Task<ToolInvocationResult> Answer(FunctionCallContent call, CancellationToken token)
        {
            var now = Interlocked.Increment(ref _now);
            lock (this)
                Max = Math.Max(Max, now);
            try
            {
                await Task.Delay(hold, token);
                return await Default(call, token);
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }
    }
}

public sealed class ToolGraphExecutionTests
{
    private const string Open = """{"id":"open","call":"SearchIssues","args":{"query":"q"}}""";

    // ---- onError fallback ----

    [Fact(Timeout = 60_000)]
    public async Task AFallback_RunsWhenTheStepFails_AndItsLastResultReplacesTheFailedOne()
    {
        var (result, scope) = await PlanRun.RunAsync(
            """{"id":"w","call":"AddComment","args":{"id":"1","text":"a"},"onError":{"fallback":[{"call":"SetLabels","args":{"id":"fb","labels":["x"]}}]},"show":true},"""
            + """{"id":"r","call":"AddComment","args":{"id":"${w.id}","text":"t"}}""",
            PlanRun.FailOn("AddComment", "id", "1"));

        Assert.Equal("completed", result.GetProperty("status").GetString());
        // The step succeeded with the fallback's result, and says what failed.
        Assert.Equal("succeeded", PlanRun.Status(result, "w"));
        Assert.Equal("fallback", PlanRun.Reason(result, "w"));
        Assert.Equal("error", PlanRun.Code(result, "w"));
        Assert.Equal("""{"id":"fb"}""", PlanRun.Output(result, "w"));
        Assert.Equal("succeeded", PlanRun.Status(result, "steps[0].onError.fallback[0]"));
        // References read the fallback's result.
        Assert.Equal("fb", PlanRun.Text(scope.Calls.Last(), "id"));
        // The fallback step is an ordinary child call with its own step path.
        var link = scope.Groups.SelectMany(static g => g.Links!).Single(static l => l!.StepId == "steps[0].onError.fallback[0]");
        Assert.Equal("plan-1", link!.PlanId);
    }

    [Fact(Timeout = 60_000)]
    public async Task ALiteralObject_WorksInAFallbackValue_AndInAPlainValueStep()
    {
        var (result, _) = await PlanRun.RunAsync(
            """{"id":"w","call":"AddComment","args":{"id":"1","text":"a"},"onError":{"fallback":[{"value":{"literal":{"status":"failed"}}}]},"show":true},"""
            + """{"id":"v","value":{"literal":{"status":"ok","n":2}},"show":true}""",
            PlanRun.FailOn("AddComment", "id", "1"));

        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("""{"status":"failed"}""", PlanRun.Output(result, "w"));
        Assert.Equal("""{"status":"ok","n":2}""", PlanRun.Output(result, "v"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AFallbackThatFailsToo_FailsTheStepWithBothErrors_AndSkipsItsDependents()
    {
        var (result, scope) = await PlanRun.RunAsync(
            """{"id":"w","call":"AddComment","args":{"id":"1","text":"a"},"onError":{"fallback":[{"call":"SetLabels","args":{"id":"fb","labels":["x"]}}]}},"""
            + """{"id":"r","call":"SearchIssues","args":{"query":"${w.id}"}}""",
            (call, _) => Task.FromResult(call.Name is "AddComment" or "SetLabels" ? FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "boom " + call.Name) : PlanRun.Default(call, default).Result));

        Assert.Equal("failed", PlanRun.Status(result, "w"));
        var message = PlanRun.Step(result, "w").GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("boom AddComment", message, StringComparison.Ordinal);
        Assert.Contains("fallback failed too", message, StringComparison.Ordinal);
        Assert.Contains("boom SetLabels", message, StringComparison.Ordinal);
        Assert.Equal("failed", PlanRun.Status(result, "steps[0].onError.fallback[0]"));
        Assert.Equal("skipped", PlanRun.Status(result, "r"));
        Assert.Equal("dependency_failed", PlanRun.Reason(result, "r"));
        Assert.DoesNotContain(scope.Calls, static c => c.Name == "SearchIssues");
    }

    [Fact(Timeout = 60_000)]
    public async Task AFallbackWithSeveralSteps_RunsThemInOrder_AndReadsTheOuterSteps()
    {
        var (result, scope) = await PlanRun.RunAsync(
            Open + ","
            + """{"id":"w","call":"AddComment","args":{"id":"1","text":"a"},"onError":{"fallback":[""" 
            + """{"id":"first","call":"AddComment","args":{"id":"f1","text":"n=${open.total}"}},"""
            + """{"call":"SetLabels","args":{"id":"${first.id}","labels":["x"]}}]},"show":true}""",
            PlanRun.FailOn("AddComment", "id", "1"));

        Assert.True(PlanRun.Status(result, "w") == "succeeded", result.GetRawText());
        Assert.Equal("""{"id":"f1"}""", PlanRun.Output(result, "w"));
        Assert.Equal(["1", "f1", "f1"], scope.Calls.Where(static c => c.Name != "SearchIssues").Select(static c => PlanRun.Text(c, "id")));
        Assert.Equal("n=3", PlanRun.Text(scope.Calls.First(static c => c.Name == "AddComment" && PlanRun.Text(c, "id") == "f1"), "text"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AFallbackInAnEach_FillsThatItemsSlot_AndTheFailureIsStillListed()
    {
        var (result, scope) = await PlanRun.RunAsync(
            Open + ","
            + """{"id":"st","each":"${open.items}","call":"AddComment","args":{"id":"${item.id}","text":"t"},"onError":{"fallback":[{"call":"SetLabels","args":{"id":"fb-${item.id}","labels":["x"]}}]},"show":true},"""
            + """{"id":"n","from":"${st}","count":true,"show":true}""",
            PlanRun.FailOn("AddComment", "id", "i2"));

        Assert.Equal("""[{"id":"i1"},{"id":"fb-i2"},{"id":"i3"}]""", PlanRun.Output(result, "st"));
        Assert.Equal("3", PlanRun.Output(result, "n"));
        var iterations = PlanRun.Step(result, "st").GetProperty("iterations");
        Assert.Equal(3, iterations.GetProperty("count").GetInt32());
        Assert.Equal(["1"], PlanRun.Failed(result, "st"));
        // Every failure was recovered: the step reports the failure with the fallback.
        Assert.Equal("succeeded", PlanRun.Status(result, "st"));
        Assert.Equal("fallback", PlanRun.Reason(result, "st"));
        // The fallback call knows its item.
        var link = scope.Groups.SelectMany(static g => g.Links!).Single(static l => l!.StepId == "steps[1].onError.fallback[0]");
        Assert.Equal("1", link!.ItemId);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnEachItemWhoseFallbackFails_IsNullAndTheStepFails()
    {
        var (result, _) = await PlanRun.RunAsync(
            Open + ","
            + """{"id":"st","each":"${open.items}","call":"AddComment","args":{"id":"${item.id}","text":"t"},"onError":{"fallback":[{"call":"SetLabels","args":{"id":"fb-${item.id}","labels":["x"]}}]}},"""
            + """{"id":"all","from":"${st}","show":true}""",
            (call, token) => Task.FromResult(call.Name == "SetLabels" || call.Name == "AddComment" && PlanRun.Text(call, "id") == "i2"
                ? FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "boom")
                : PlanRun.Default(call, token).Result));

        Assert.Equal("failed", PlanRun.Status(result, "st"));
        Assert.Equal("""[{"id":"i1"},null,{"id":"i3"}]""", PlanRun.Output(result, "all"));
        Assert.Equal(["1"], PlanRun.Failed(result, "st"));
    }

    // ---- each ----

    private static string Items(int count) =>
        "{\"items\":[" + string.Join(",", Enumerable.Range(1, count).Select(static i => $$"""{"id":"i{{i}}","title":"T{{i}}","labels":[]}""")) + "],\"total\":" + count + "}";

    private static Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> WithItems(int count, Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> rest) =>
        (call, token) => call.Name == "SearchIssues" ? Task.FromResult(FakePlanScope.Ok(call, Items(count))) : rest(call, token);

    [Fact(Timeout = 60_000)]
    public async Task ReadOnlyItems_RunTogether_UpToTheCap()
    {
        var concurrency = new PlanRun.Concurrency(TimeSpan.FromMilliseconds(80));
        var (result, _) = await PlanRun.RunAsync(
            Open + "," + """{"id":"st","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}}""",
            WithItems(8, concurrency.Answer));
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal(4, concurrency.Max);

        // The plan's own cap lowers it.
        var capped = new PlanRun.Concurrency(TimeSpan.FromMilliseconds(80));
        await PlanRun.RunAsync(
            Open + "," + """{"id":"st","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}}""",
            WithItems(8, capped.Answer), tail: ",\"maxConcurrency\":2");
        Assert.Equal(2, capped.Max);
    }

    [Fact(Timeout = 60_000)]
    public async Task ItemsOfAStateChangingTool_RunOneAtATimeInItemOrder_UnlessTheStepOptsIn()
    {
        var order = new ConcurrentQueue<string>();
        var concurrency = new PlanRun.Concurrency(TimeSpan.FromMilliseconds(40));
        var (result, _) = await PlanRun.RunAsync(
            Open + "," + """{"id":"w","each":"${open.items}","call":"AddComment","args":{"id":"${item.id}","text":"t"}}""",
            WithItems(5, (call, token) => { order.Enqueue(PlanRun.Text(call, "id")); return concurrency.Answer(call, token); }));
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal(1, concurrency.Max);
        Assert.Equal(["i1", "i2", "i3", "i4", "i5"], order);

        var together = new PlanRun.Concurrency(TimeSpan.FromMilliseconds(80));
        await PlanRun.RunAsync(
            Open + "," + """{"id":"w","each":"${open.items}","maxConcurrency":3,"call":"AddComment","args":{"id":"${item.id}","text":"t"}}""",
            WithItems(6, together.Answer));
        Assert.Equal(3, together.Max);
    }

    [Fact(Timeout = 60_000)]
    public async Task EachItems_AreSubmittedAsEachItemsGroups_WithTheirItemIdsInThePlanLink()
    {
        var (_, scope) = await PlanRun.RunAsync(
            Open + "," + """{"id":"st","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}}""");
        var groups = scope.Groups.Where(static g => g.Kind == InvocationGroupKind.EachItems).ToList();
        Assert.Equal(3, groups.Count);
        Assert.All(groups, static g => Assert.Single(g.Calls));
        Assert.Equal(["0", "1", "2"], groups.Select(static g => g.Links![0]!.ItemId).Order());
        Assert.All(groups, static g => Assert.Equal("st", g.Links![0]!.StepId));
    }

    [Fact(Timeout = 60_000)]
    public async Task EachOverAListWrittenInThePlan_RunsOncePerValue_AndItsValuesAreData()
    {
        // The last value is spelled like an operator: it stays an object.
        var (result, scope) = await PlanRun.RunAsync(
            """{"id":"c","each":[{"id":"3"},{"id":"17"},{"id":"add"}],"call":"AddComment","args":{"id":"${item.id}","text":"t"},"show":true},"""
            + """{"id":"g","each":[2,4],"as":"n","steps":[{"id":"big","when":{"gt":["${n}",3]},"call":"AddComment","args":{"id":"n${n}","text":"t"}}]},"""
            + """{"id":"none","each":[],"call":"AddComment","args":{"id":"x","text":"t"},"show":true}""");

        Assert.Equal("""[{"id":"3"},{"id":"17"},{"id":"add"}]""", PlanRun.Output(result, "c"));
        Assert.Equal("succeeded", PlanRun.Status(result, "none"));
        Assert.Equal(["3", "17", "add", "n4"], scope.Calls.Select(static c => PlanRun.Text(c, "id")));
    }

    [Fact(Timeout = 60_000)]
    public async Task AnEachWrittenInsideAnEach_RunsForEveryOuterItem()
    {
        var (_, scope) = await PlanRun.RunAsync(
            """{"each":["a","b"],"as":"x","steps":[{"each":[1,2],"as":"y","call":"AddComment","args":{"id":"${x}${y}","text":"t"}}]}""");
        Assert.Equal(["a1", "a2", "b1", "b2"], scope.Calls.Select(static c => PlanRun.Text(c, "id")));
    }

    [Fact(Timeout = 60_000)]
    public async Task AGroupWithEach_RunsItsStepsPerItem_ItsResultIsTheListOfLastResults_AndAFailedItemIsNull()
    {
        var (result, scope) = await PlanRun.RunAsync(
            Open + "," + """{"id":"g","each":"${open.items}","as":"issue","steps":[{"id":"a","call":"GetBuildStatus","args":{"buildId":"${issue.id}"}},{"id":"b","call":"AddComment","args":{"id":"${issue.id}","text":"${a.status}"}}]},"""
            + """{"id":"all","from":"${g}","show":true}""",
            PlanRun.FailOn("AddComment", "id", "i2"));

        Assert.Equal("failed", PlanRun.Status(result, "g"));
        Assert.Equal(["1"], PlanRun.Failed(result, "g"));
        Assert.Equal(3, PlanRun.Step(result, "g").GetProperty("iterations").GetProperty("count").GetInt32());
        // The steps inside report for all their items: b failed in one of them.
        Assert.Equal("succeeded", PlanRun.Status(result, "a"));
        Assert.Equal("failed", PlanRun.Status(result, "b"));
        // The group's slot per item is its last step's result; the failed item is null.
        Assert.Equal("""[{"id":"i1"},null,{"id":"i3"}]""", PlanRun.Output(result, "all"));
        // Each inner call carries the item it ran for, and reads that item's earlier result.
        var links = scope.Groups.SelectMany(static g => g.Links!).Where(static l => l!.StepId == "b").Select(static l => l!.ItemId).Order();
        Assert.Equal(["0", "1", "2"], links);
        Assert.Equal(3, scope.Calls.Count(static c => c.Name == "AddComment" && PlanRun.Text(c, "text") == "Succeeded"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AnEachWithAStopPolicy_StopsThePlan_CancelsItemsStillRunning_AndLaterStepsAreNotRun()
    {
        var slow = new TaskCompletionSource();
        var otherRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = 0;
        var (result, _) = await PlanRun.RunAsync(
            Open + "," + """{"id":"w","each":"${open.items}","call":"AddComment","maxConcurrency":3,"args":{"id":"${item.id}","text":"t"},"onError":"stop"},"""
            + """{"id":"after","call":"GetBuildStatus","args":{"buildId":"b"},"after":["w"]}""",
            async (call, token) =>
            {
                if (call.Name == "AddComment" && PlanRun.Text(call, "id") == "i2")
                {
                    // Fail only once another item is running, so there is something left to cancel (no race on a loaded machine).
                    await Task.WhenAny(otherRunning.Task, Task.Delay(5_000));
                    return FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "boom");
                }
                if (call.Name == "AddComment")
                {
                    try
                    {
                        otherRunning.TrySetResult();
                        await Task.Delay(10_000, token);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Increment(ref cancelled);
                        return FakePlanScope.Fail(call, FunctionInvocationOutcome.Cancelled(), "cancelled");
                    }
                }
                return await PlanRun.Default(call, token);
            });

        Assert.Equal("failed", PlanRun.Status(result, "w"));
        Assert.Equal("not_run", PlanRun.Status(result, "after"));
        Assert.Equal("stopped", result.GetProperty("reason").GetString());
        Assert.True(cancelled > 0, "the items still running were not cancelled");
    }

    // ---- repeat ----

    [Fact(Timeout = 60_000)]
    public async Task ARepeat_ReportsItsRuns_AndWhetherUntilHeldOrMaxWasReached()
    {
        var runs = 0;
        var (held, _) = await PlanRun.RunAsync(
            """{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":5},"show":["status"]}""",
            (call, _) => Task.FromResult(FakePlanScope.Ok(call, Interlocked.Increment(ref runs) is var n && n < 3 ? $$"""{"status":"Running","n":{{n}}}""" : """{"status":"Succeeded"}"""))); 
        Assert.Equal("succeeded", PlanRun.Status(held, "poll"));
        Assert.Equal("until_held", PlanRun.Reason(held, "poll"));
        Assert.Equal(3, PlanRun.Step(held, "poll").GetProperty("iterations").GetProperty("count").GetInt32());
        // The step's result is the last run's.
        Assert.Equal("""{"status":"Succeeded"}""", PlanRun.Output(held, "poll"));

        var more = 0;
        var (maxed, scope) = await PlanRun.RunAsync(
            """{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":3}}""",
            (call, _) => Task.FromResult(FakePlanScope.Ok(call, $$"""{"status":"Running","n":{{Interlocked.Increment(ref more)}}}""")));
        Assert.Equal("succeeded", PlanRun.Status(maxed, "poll"));
        Assert.Equal("max_reached", PlanRun.Reason(maxed, "poll"));
        Assert.Equal(3, PlanRun.Step(maxed, "poll").GetProperty("iterations").GetProperty("count").GetInt32());
        Assert.Equal([0, 1, 2], scope.Groups.Select(static g => g.Links![0]!.Attempt).Order());
    }

    [Fact(Timeout = 60_000)]
    public async Task APollingStepThatReturnsTheSameOutput_KeepsLoopingUntilMax()
    {
        // Graph ends a loop whose output did not change unless the edge follows an unchanged output: a poll that says Running
        // twice must be asked again.
        var (result, scope) = await PlanRun.RunAsync(
            """{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":4}}""",
            (call, _) => Task.FromResult(FakePlanScope.Ok(call, """{"status":"Running"}""")));
        Assert.Equal(4, scope.Groups.Count);
        Assert.Equal("max_reached", PlanRun.Reason(result, "poll"));
    }

    [Fact(Timeout = 60_000)]
    public async Task ARepeatsDelay_IsWaitedBetweenRuns()
    {
        var stamps = new ConcurrentQueue<DateTimeOffset>();
        var (_, scope) = await PlanRun.RunAsync(
            """{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":3,"delay":"300ms"}}""",
            (call, _) => { stamps.Enqueue(DateTimeOffset.UtcNow); return Task.FromResult(FakePlanScope.Ok(call, """{"status":"Running"}""")); });
        Assert.Equal(3, scope.Groups.Count);
        var times = stamps.ToList();
        Assert.True(times[1] - times[0] >= TimeSpan.FromMilliseconds(250), (times[1] - times[0]).ToString());
        Assert.True(times[2] - times[1] >= TimeSpan.FromMilliseconds(250), (times[2] - times[1]).ToString());
    }

    [Fact(Timeout = 60_000)]
    public async Task ALongRepeatDelay_SuspendsThePlan_AndTheResultSaysSo()
    {
        // 30 seconds or more is journaled and the execution suspends; resuming a plan is 6.7.
        var (result, scope) = await PlanRun.RunAsync(
            """{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":3,"delay":"45s"}},{"id":"after","call":"SearchIssues","args":{"query":"q"},"after":["poll"]}""",
            (call, _) => Task.FromResult(FakePlanScope.Ok(call, """{"status":"Running"}""")));
        Assert.Equal("suspended", result.GetProperty("reason").GetString());
        Assert.Equal("partial", result.GetProperty("status").GetString());
        Assert.Equal("suspended", PlanRun.Reason(result, "poll"));
        Assert.Equal("not_run", PlanRun.Status(result, "after"));
        Assert.Single(scope.Groups);
    }

    [Fact(Timeout = 60_000)]
    public async Task ARepeat_ReadsOuterSteps_AndAFailedRunEndsTheLoop()
    {
        var (result, scope) = await PlanRun.RunAsync(
            Open + "," + """{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"all":[{"equals":["${poll.status}","Succeeded"]},{"gt":["${open.total}",1]}]},"max":4}}""");
        Assert.Equal("until_held", PlanRun.Reason(result, "poll"));
        Assert.Single(scope.Calls, static c => c.Name == "GetBuildStatus");

        var runs = 0;
        var (failed, _) = await PlanRun.RunAsync(
            """{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":4}},{"id":"next","call":"SearchIssues","args":{"query":"q"},"after":["poll"]}""",
            (call, token) => Interlocked.Increment(ref runs) == 2 && call.Name == "GetBuildStatus"
                ? Task.FromResult(FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "boom"))
                : Task.FromResult(call.Name == "GetBuildStatus" ? FakePlanScope.Ok(call, $$"""{"status":"Running","n":{{runs}}}""") : PlanRun.Default(call, token).Result));
        Assert.Equal("failed", PlanRun.Status(failed, "poll"));
        Assert.Equal(2, PlanRun.Step(failed, "poll").GetProperty("iterations").GetProperty("count").GetInt32());
        Assert.Equal(["1"], PlanRun.Failed(failed, "poll"));
        Assert.Equal("skipped", PlanRun.Status(failed, "next"));
    }

    [Fact(Timeout = 60_000)]
    public async Task ARepeatInAnEach_LoopsPerItem_ReadingItsItemAndOuterSteps()
    {
        var calls = new ConcurrentDictionary<string, int>();
        var (result, _) = await PlanRun.RunAsync(
            Open + "," + """{"id":"poll","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"},"repeat":{"until":{"any":[{"equals":["${item.id}","i1"]},{"lt":["${open.total}",0]}]},"max":3}}""",
            (call, _) =>
            {
                if (call.Name == "SearchIssues")
                    return Task.FromResult(FakePlanScope.Ok(call, PlanRun.Issues));
                var n = calls.AddOrUpdate(PlanRun.Text(call, "buildId"), 1, static (_, count) => count + 1);
                return Task.FromResult(FakePlanScope.Ok(call, $$"""{"status":"Running","n":{{n}}}"""));
            });
        // The item i1 holds at once; the others run to max.
        Assert.Equal([1, 3, 3], new[] { "i1", "i2", "i3" }.Select(id => calls[id]));
        Assert.Equal(3, PlanRun.Step(result, "poll").GetProperty("iterations").GetProperty("count").GetInt32());
    }

    [Fact(Timeout = 60_000)]
    public async Task ARepeatOverAGroup_RunsTheGroupAgain_AndItsResultIsTheLastRuns()
    {
        var runs = 0;
        var (result, scope) = await PlanRun.RunAsync(
            """{"id":"g","steps":[{"id":"a","call":"GetBuildStatus","args":{"buildId":"b"}}],"repeat":{"until":{"equals":["${g.status}","Succeeded"]},"max":5},"show":true}""",
            (call, _) => Task.FromResult(FakePlanScope.Ok(call, Interlocked.Increment(ref runs) < 3 ? $$"""{"status":"Running","n":{{runs}}}""" : """{"status":"Succeeded"}""")));
        Assert.Equal("succeeded", PlanRun.Status(result, "g"));
        Assert.Equal("until_held", PlanRun.Reason(result, "g"));
        Assert.Equal(3, scope.Groups.Count);
        Assert.Equal("""{"status":"Succeeded"}""", PlanRun.Output(result, "g"));
    }

    // ---- termination (048 9.10) ----

    [Fact(Timeout = 60_000)]
    public async Task ThePlansDeadline_CancelsRunningCalls_AndTheStepsNotStartedAreNotRun()
    {
        var cancelled = new TaskCompletionSource();
        var clock = new PlanClock();
        var (result, _) = await PlanRun.RunAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"b"}}""",
            async (call, token) =>
            {
                try
                {
                    clock.Advance(TimeSpan.FromMilliseconds(300)); // the plan's time runs out while the call runs
                    await Task.Delay(10_000, token);
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
                    throw;
                }
                return await PlanRun.Default(call, token);
            },
            options: new ToolGraphRunOptions { Time = clock, Compile = new ToolGraphCompileOptions { Config = new ToolGraphSettings { Timeout = TimeSpan.FromMilliseconds(300) } } });

        await cancelled.Task;
        Assert.Equal("failed", result.GetProperty("status").GetString());
        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        Assert.Equal("failed", PlanRun.Status(result, "w1"));
        Assert.Equal("timeout", PlanRun.Code(result, "w1"));
        Assert.Equal("not_run", PlanRun.Status(result, "w2"));
    }

    [Fact(Timeout = 60_000)]
    public async Task APlansOwnTimeout_LowersTheDeadline_AndFinishedStepsKeepTheirResults()
    {
        var clock = new PlanClock();
        var (result, _) = await PlanRun.RunAsync(
            """{"id":"r","call":"SearchIssues","args":{"query":"q"}},{"id":"slow","call":"AddComment","args":{"id":"1","text":"a"},"after":["r"]}""",
            async (call, token) =>
            {
                if (call.Name == "AddComment")
                {
                    clock.Advance(TimeSpan.FromSeconds(1)); // the plan's time runs out while the second step runs
                    await Task.Delay(10_000, token);
                }
                return await PlanRun.Default(call, token);
            },
            tail: ",\"timeout\":\"1s\"",
            options: new ToolGraphRunOptions { Time = clock });

        Assert.Equal("partial", result.GetProperty("status").GetString());
        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        Assert.Equal("succeeded", PlanRun.Status(result, "r"));
        Assert.Equal("timeout", PlanRun.Code(result, "slow"));
    }

    [Fact(Timeout = 60_000)]
    public async Task ACallCancelledBeforeItsStepSeesTheCancellation_IsCancelled_NotAFailedSubmission()
    {
        // A cancelled plan cancels the call's token and the step's one after the other. Here the step's never follows.
        var (result, _) = await PlanRun.RunAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"}}""",
            (_, _) => throw new OperationCanceledException());

        Assert.Equal("cancelled", PlanRun.Code(result, "w1"));
    }

    [Fact(Timeout = 60_000)]
    public async Task CancellingTheRun_EndsItCancelled_WithTheRunningStepCancelled()
    {
        using var source = new CancellationTokenSource();
        var (result, _) = await PlanRun.RunAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"b"}}""",
            async (call, token) =>
            {
                _ = source.CancelAsync(); // while the call runs
                await Task.Delay(10_000, token);
                return await PlanRun.Default(call, token);
            },
            cancellationToken: source.Token);

        Assert.Equal("cancelled", result.GetProperty("status").GetString());
        Assert.Equal("cancelled", result.GetProperty("reason").GetString());
        Assert.Equal("cancelled", PlanRun.Code(result, "w1"));
        Assert.Equal("not_run", PlanRun.Status(result, "w2"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AStopStep_EndsThePlan_RemainingStepsAreNotRun()
    {
        var (result, scope) = await PlanRun.RunAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"},"onError":"stop"},{"id":"w2","call":"AddComment","args":{"id":"2","text":"b"}},{"id":"r","call":"SearchIssues","args":{"query":"q"},"after":["w2"]}""",
            PlanRun.FailOn("AddComment", "id", "1"));
        Assert.Equal("failed", PlanRun.Status(result, "w1"));
        Assert.Equal("not_run", PlanRun.Status(result, "w2"));
        Assert.Equal("not_run", PlanRun.Status(result, "r"));
        Assert.Equal("stopped", result.GetProperty("reason").GetString());
        Assert.Single(scope.Calls);
    }

    [Fact(Timeout = 60_000)]
    public async Task ADeniedCall_FailsItsStepWithTheDenialCode_AndItsDependentsAreSkipped()
    {
        var (result, scope) = await PlanRun.RunAsync(
            """{"id":"w","call":"AddComment","args":{"id":"1","text":"a"}},{"id":"r","call":"SearchIssues","args":{"query":"${w.id}"}},{"id":"free","call":"GetBuildStatus","args":{"buildId":"b"}}""",
            (call, token) => call.Name == "AddComment"
                ? Task.FromResult(FakePlanScope.Fail(call, FunctionInvocationOutcome.Denied("permission_denied"), "The user refused."))
                : PlanRun.Default(call, token));

        Assert.Equal("failed", PlanRun.Status(result, "w"));
        Assert.Equal("permission_denied", PlanRun.Code(result, "w"));
        Assert.Equal("skipped", PlanRun.Status(result, "r"));
        Assert.Equal("dependency_failed", PlanRun.Reason(result, "r"));
        Assert.Equal("succeeded", PlanRun.Status(result, "free"));
        Assert.DoesNotContain(scope.Calls, static c => c.Name == "SearchIssues");
    }

    // ---- show on lists ----

    [Fact(Timeout = 60_000)]
    public async Task ShowOnAList_SelectsFieldsOfEachItem_KeepingNesting()
    {
        var (result, _) = await PlanRun.RunAsync(
            Open + "," + """{"id":"top","from":"${open.items}","take":2,"show":["id","title"]},"""
            + """{"id":"labels","from":"${open.items}","take":2,"pick":["id","labels"],"show":["labels.0"]},"""
            + """{"id":"deep","call":"SearchIssues","args":{"query":"q"},"show":["total","items.0.id","items.1.title"]}""");

        Assert.Equal("""[{"id":"i1","title":"Login"},{"id":"i2","title":"Logout"}]""", PlanRun.Output(result, "top"));
        Assert.Equal("""[{"labels":{"0":"bug"}},{}]""", PlanRun.Output(result, "labels"));
        // An index keeps its place under its list; nothing is flattened to a key like "items.0.id".
        Assert.Equal("""{"total":3,"items":{"0":{"id":"i1"},"1":{"title":"Logout"}}}""", PlanRun.Output(result, "deep"));
    }

    // ---- diagnostics for the 6.6 evaluation ----

    [Fact(Timeout = 60_000)]
    public async Task EachSubmittedLayer_RecordsHowLongItWaitedForItsSlowestCall()
    {
        var (result, _) = await PlanRun.RunRawAsync(
            """{"id":"a","call":"SearchIssues","args":{"query":"x"}},{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"}}""",
            async (call, token) =>
            {
                if (call.Name == "GetBuildStatus")
                    await Task.Delay(150, token);
                return await PlanRun.Default(call, token);
            });

        var timing = Assert.Single(result.LayerTimings);
        Assert.Equal(InvocationGroupKind.PlanLayer, timing.Kind);
        Assert.Equal(2, timing.Calls);
        Assert.True(timing.Elapsed >= TimeSpan.FromMilliseconds(120), timing.Elapsed.ToString());
        // It is a diagnostic: the model never sees it.
        Assert.DoesNotContain("elapsed", result.ToJson().GetRawText(), StringComparison.OrdinalIgnoreCase);
    }
}
