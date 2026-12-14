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
        "GetBuildStatus" => FakePlanScope.Ok(call, """{"status":"Succeeded","url":"u"}"""),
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
        var errors = ToolGraphPlanChecker.Check(plan, ToolGraphCompilerCatalog.Instance, options?.Compile.Config ?? new ToolGraphConfig(), ToolGraphPlanChecker.DefaultExcluded);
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
}
