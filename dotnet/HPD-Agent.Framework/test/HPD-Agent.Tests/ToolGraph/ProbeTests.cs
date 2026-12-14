using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;
using Xunit.Abstractions;

namespace HPD.Agent.Tests.ToolGraph;

public sealed class ProbeTests(ITestOutputHelper output)
{
    private static Task<ToolInvocationResult> Default(FunctionCallContent call, CancellationToken _) => Task.FromResult(call.Name switch
    {
        "SearchIssues" => FakePlanScope.Ok(call, """{"items":[{"id":"i1","title":"Login","labels":["bug"]},{"id":"i2","title":"Logout","labels":[]},{"id":"i3","title":"Crash","labels":["bug"]}],"total":3}"""),
        "GetBuildStatus" => FakePlanScope.Ok(call, """{"status":"Succeeded","url":"u"}"""),
        _ => FakePlanScope.Ok(call, """{"id":"x"}""")
    });

    private async Task Probe(string steps, Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>>? answer = null, string tail = "")
    {
        var scope = new FakePlanScope(answer ?? Default);
        var plan = ToolGraphCompilerHarness.Plan(steps, tail);
        var errors = ToolGraphPlanChecker.Check(plan, ToolGraphCompilerCatalog.Instance, new ToolGraphConfig(), ToolGraphPlanChecker.DefaultExcluded);
        output.WriteLine("check: " + string.Join("; ", errors.Select(static e => $"{e.Path}: {e.Message}")));
        try
        {
            var result = await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope, new ToolGraphRunOptions { PlanId = "p" });
            output.WriteLine(result.ToJson().GetRawText());
        }
        catch (Exception e) { output.WriteLine("THROW " + e); }
        foreach (var g in scope.Groups) output.WriteLine($"group {g.Kind}: " + string.Join(",", g.Calls.Select(c => c.Name + ":" + string.Join("/", c.Arguments!.Values))));
    }

    [Fact] public async Task GroupFail() => await Probe("""{"id":"g","steps":[{"id":"a","call":"AddComment","args":{"id":"1","text":"a"}},{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"}}]},{"id":"z","call":"SearchIssues","args":{"query":"q"},"after":["g"]}""",
        (c, t) => Task.FromResult(c.Name == "AddComment" ? FakePlanScope.Fail(c, FunctionInvocationOutcome.Failed(), "boom") : Default(c, t).Result));

    [Fact] public async Task Ended()
    {
        var scope = new FakePlanScope(Default);
        var plan = ToolGraphCompilerHarness.Plan("""{"id":"a","call":"SearchIssues","args":{"query":"x"}}""");
        var result = (await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope, new ToolGraphRunOptions { IsTerminated = static () => true })).ToJson();
        output.WriteLine(result.GetRawText());
    }

    private static Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> FailOn(string name, string arg, string value) =>
        (c, t) => Task.FromResult(c.Name == name && c.Arguments!.TryGetValue(arg, out var v) && v?.ToString()!.Trim('"') == value ? FakePlanScope.Fail(c, FunctionInvocationOutcome.Failed(), "boom") : Default(c, t).Result);

    [Fact] public async Task FallbackOk() => await Probe("""{"id":"w","call":"AddComment","args":{"id":"1","text":"a"},"onError":{"fallback":[{"call":"SetLabels","args":{"id":"fb","labels":["x"]}}]},"show":true},{"id":"r","call":"AddComment","args":{"id":"${w.id}","text":"t"}}""", FailOn("AddComment","id","1"));
    [Fact] public async Task FallbackFails() => await Probe("""{"id":"w","call":"AddComment","args":{"id":"1","text":"a"},"onError":{"fallback":[{"call":"SetLabels","args":{"id":"fb","labels":["x"]}}]}},{"id":"r","call":"SearchIssues","args":{"query":"${w.id}"}}""", (c,t)=>Task.FromResult(c.Name is "AddComment" or "SetLabels" ? FakePlanScope.Fail(c, FunctionInvocationOutcome.Failed(), "boom "+c.Name) : Default(c,t).Result));
    [Fact] public async Task FallbackEach() => await Probe("""{"id":"open","call":"SearchIssues","args":{"query":"q"}},{"id":"st","each":"${open.items}","call":"AddComment","args":{"id":"${item.id}","text":"t"},"onError":{"fallback":[{"call":"SetLabels","args":{"id":"fb-${item.id}","labels":["x"]}}]},"show":true},{"id":"n","from":"${st}","count":true,"show":true}""", FailOn("AddComment","id","i2"));
    [Fact] public async Task GroupEach() => await Probe("""{"id":"open","call":"SearchIssues","args":{"query":"q"}},{"id":"g","each":"${open.items}","as":"issue","steps":[{"id":"a","call":"GetBuildStatus","args":{"buildId":"${issue.id}"}},{"id":"b","call":"AddComment","args":{"id":"${issue.id}","text":"${a.status}"}}],"show":true}""", FailOn("AddComment","id","i2"));
    [Fact] public async Task RepeatMatrix() { var n=0; await Probe("""{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":5,"delay":"1ms"},"show":true}""", (c,t)=>Task.FromResult(FakePlanScope.Ok(c, """{"status":"Running"}"""))); }

    private async Task Probe2(string steps, Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> answer, ToolGraphRunOptions options, CancellationToken token = default, string tail = "")
    {
        var scope = new FakePlanScope(answer);
        var plan = ToolGraphCompilerHarness.Plan(steps, tail);
        var result = await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope, options, token);
        output.WriteLine(result.ToJson().GetRawText());
    }
    [Fact] public async Task Timeout() => await Probe2("""{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"b"}}""",
        async (c,t) => { await Task.Delay(5000, t); return Default(c,t).Result; }, new ToolGraphRunOptions { Compile = new ToolGraphCompileOptions { Config = new ToolGraphConfig { Timeout = TimeSpan.FromMilliseconds(300) } } });
    [Fact] public async Task Stop() => await Probe2("""{"id":"r","call":"SearchIssues","args":{"query":"x"}},{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"},"onError":"stop"},{"id":"w2","call":"AddComment","args":{"id":"2","text":"b"}}""",
        async (c,t) => { if (c.Name=="SearchIssues") { try { await Task.Delay(5000, t); } catch (OperationCanceledException) { output.WriteLine("CANCELLED " + c.Name); return FakePlanScope.Fail(c, FunctionInvocationOutcome.Cancelled(), "was cancelled"); } } output.WriteLine("W " + c.Name); return FakePlanScope.Fail(c, FunctionInvocationOutcome.Failed(), "boom"); }, new ToolGraphRunOptions());
    [Fact] public async Task Cancel() { using var cts = new CancellationTokenSource(300); await Probe2("""{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"b"}}""",
        async (c,t) => { await Task.Delay(5000, t); return Default(c,t).Result; }, new ToolGraphRunOptions(), cts.Token); }
}
