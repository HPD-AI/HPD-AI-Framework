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
}
