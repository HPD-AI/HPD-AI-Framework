using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>An invocation scope that answers each call with a script and records the groups it was handed.</summary>
internal sealed class FakePlanScope(Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> answer) : IPlanInvocationScope
{
    internal sealed record Group(InvocationGroupKind Kind, IReadOnlyList<FunctionCallContent> Calls, IReadOnlyList<PlanLink?>? Links);

    public ConcurrentQueue<Group> Groups { get; } = new();

    public IEnumerable<FunctionCallContent> Calls => Groups.SelectMany(static g => g.Calls);

    public async Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
        InvocationGroupKind kind, IReadOnlyList<FunctionCallContent> functionCalls, IReadOnlyList<PlanLink?>? planLinks,
        AgentRunConfig? runConfig = null, CancellationToken cancellationToken = default)
    {
        Groups.Enqueue(new Group(kind, functionCalls, planLinks));
        return await Task.WhenAll(functionCalls.Select(call => answer(call, cancellationToken)));
    }

    public Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
        IReadOnlyList<FunctionCallContent> functionCalls, AgentRunConfig? runConfig = null, InvocationIdentity? parentInvocation = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public static ToolInvocationResult Ok(FunctionCallContent call, string json)
    {
        using var document = JsonDocument.Parse(json);
        return new ToolInvocationResult
        {
            CallId = call.CallId,
            FunctionName = call.Name,
            Payload = new ToolResultPayload(Json: document.RootElement.Clone()),
            Outcome = FunctionInvocationOutcome.Success,
            Settlement = FunctionBodySettlement.Settled
        };
    }

    public static ToolInvocationResult Fail(FunctionCallContent call, FunctionInvocationOutcome outcome, string text) => new()
    {
        CallId = call.CallId,
        FunctionName = call.Name,
        Payload = new ToolResultPayload(Text: text),
        Outcome = outcome,
        Settlement = FunctionBodySettlement.Settled
    };

    public static string Arg(FunctionCallContent call, string name) => ((JsonElement)call.Arguments![name]!).GetRawText();
}

public sealed class ToolGraphRunTests
{
    private const string Issues = """{"items":[{"id":"i1","title":"Login","labels":["bug"]},{"id":"i2","title":"Logout","labels":[]},{"id":"i3","title":"Crash","labels":["bug"]}],"total":3}""";

    // Answers like the tools of the compiler catalog would.
    private static Task<ToolInvocationResult> Default(FunctionCallContent call, CancellationToken _) => Task.FromResult(call.Name switch
    {
        "SearchIssues" => FakePlanScope.Ok(call, Issues),
        "GetBuildStatus" => FakePlanScope.Ok(call, """{"status":"Succeeded","url":"u"}"""),
        "GetTestResults" => FakePlanScope.Ok(call, """{"passed":4,"failed":1}"""),
        "GetBuildLogs" => FakePlanScope.Ok(call, """{"text":"log"}"""),
        _ => FakePlanScope.Ok(call, $$"""{"id":"{{FakePlanScope.Arg(call, call.Arguments!.ContainsKey("id") ? "id" : "message").Trim('"')}}"}""")
    });

    private static async Task<(JsonElement Result, FakePlanScope Scope)> RunAsync(
        string steps, Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>>? answer = null, string tail = "")
    {
        var scope = new FakePlanScope(answer ?? Default);
        var plan = ToolGraphCompilerHarness.Plan(steps, tail);
        var errors = ToolGraphPlanChecker.Check(plan, ToolGraphCompilerCatalog.Instance, new ToolGraphConfig(), ToolGraphPlanChecker.DefaultExcluded);
        Assert.True(errors.Count == 0, string.Join("; ", errors.Select(static e => $"{e.Path}: {e.Message}")));
        var result = await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope, new ToolGraphRunOptions { PlanId = "plan-1" });
        return (result.ToJson(), scope);
    }

    private static JsonElement Step(JsonElement result, string idOrPath) =>
        result.GetProperty("steps").EnumerateArray().First(step =>
            step.TryGetProperty("id", out var id) ? id.GetString() == idOrPath
            : step.TryGetProperty("path", out var path) ? path.GetString() == idOrPath
            : $"steps[{step.GetProperty("index").GetInt32()}]" == idOrPath);

    private static string Status(JsonElement result, string step) => Step(result, step).GetProperty("status").GetString()!;

    private static string? Reason(JsonElement result, string step) =>
        Step(result, step).TryGetProperty("reason", out var reason) ? reason.GetString() : null;

    [Fact(Timeout = 60_000)]
    public async Task ASingleCall_IsOneGroupOfTheTurn_WithAPlanLink()
    {
        var (result, scope) = await RunAsync("""{"id":"open","call":"SearchIssues","args":{"query":"login"},"show":["total"]}""");

        Assert.True(result.GetProperty("status").GetString() == "completed", result.GetRawText());
        Assert.Equal("succeeded", Status(result, "open"));
        Assert.Equal("""{"total":3}""", Step(result, "open").GetProperty("output").GetRawText());
        var group = Assert.Single(scope.Groups);
        Assert.Equal(InvocationGroupKind.PlanLayer, group.Kind);
        Assert.Equal(new PlanLink("plan-1", "open", null, 0), Assert.Single(group.Links!));
        Assert.True(result.TryGetProperty("schedule", out _));
    }
}
