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

    /// <summary>What the permission middleware reports to; a scripted answer can <c>EnterAsync</c> to act as a call waiting for an approval.</summary>
    public HPD.Agent.Permissions.ApprovalWaitSignal Waits { get; } = new();

    public IDisposable WatchApprovalWaits(string planId, Func<bool, ValueTask> changed, CancellationToken ended, Func<string, ValueTask>? bodyStarting = null, Action<string, bool>? callWaiting = null) =>
        Waits.Watch(planId, changed, ended, bodyStarting, callWaiting);

    /// <summary>Whether a scripted call is told to the plan as its body starts, before the script runs (the execution core does that). A test that waits for an approval first turns it off and calls <see cref="StartBody"/> itself.</summary>
    public bool AutoStartBodies { get; set; } = true;

    /// <summary>Runs before the script of every call, after the body was told to the plan (when <see cref="AutoStartBodies"/>): a test holds calls here.</summary>
    public Func<FunctionCallContent, CancellationToken, Task>? Before { get; set; }

    public ValueTask StartBody(FunctionCallContent call) => Waits.BodyStartingAsync(call.CallId.Split(':')[0], call.CallId);

    public IEnumerable<FunctionCallContent> Calls => Groups.SelectMany(static g => g.Calls);

    public async Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
        InvocationGroupKind kind, IReadOnlyList<FunctionCallContent> functionCalls, IReadOnlyList<PlanLink?>? planLinks,
        AgentRunConfig? runConfig = null, CancellationToken cancellationToken = default)
    {
        Groups.Enqueue(new Group(kind, functionCalls, planLinks));
        return await Task.WhenAll(functionCalls.Select(async call =>
        {
            if (Before is not null)
                await Before(call, cancellationToken);
            if (AutoStartBodies)
                await StartBody(call);
            return await answer(call, cancellationToken);
        }));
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
        var errors = ToolGraphPlanChecker.Check(plan, ToolGraphCompilerCatalog.Instance, new ToolGraphSettings(), ToolGraphPlanChecker.DefaultExcluded);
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

    private const string Write = """{"call":"AddComment","args":{"id":"a","text":"t"}}""";

    private static string Names(FakePlanScope.Group group) => string.Join(",", group.Calls.Select(static c => c.Name));

    [Fact(Timeout = 60_000)]
    public async Task TwoParallelReads_RunTogetherInOneGroup()
    {
        var (result, scope) = await RunAsync("""{"id":"a","call":"SearchIssues","args":{"query":"x"}},{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"}}""");

        Assert.Equal("completed", result.GetProperty("status").GetString());
        var group = Assert.Single(scope.Groups);
        // The calls of a layer are added as their handlers start, so their order inside the group is not fixed; each call keeps its own link.
        Assert.Equal(["GetBuildStatus", "SearchIssues"], group.Calls.Select(static c => c.Name).Order());
        Assert.Equal(["a", "b"], group.Links!.Select(static l => l!.StepId).Order());
        Assert.Equal(group.Calls.Select(static c => c.Name == "SearchIssues" ? "a" : "b"), group.Links!.Select(static l => l!.StepId));
    }

    [Fact(Timeout = 60_000)]
    public async Task AReadThatFeedsAWrite_RunsBeforeIt_AndTwoWritesRunInListOrder()
    {
        var (_, feeds) = await RunAsync("""{"id":"open","call":"SearchIssues","args":{"query":"x"}},{"call":"AddComment","args":{"id":"${open.items.0.id}","text":"t"}}""");
        Assert.Equal(["SearchIssues", "AddComment"], feeds.Groups.Select(Names));
        Assert.Equal("i1", ((JsonElement)feeds.Groups.Last().Calls[0].Arguments!["id"]!).GetString());

        var (_, writes) = await RunAsync("""{"call":"AddComment","args":{"id":"1","text":"a"}},{"call":"AddComment","args":{"id":"2","text":"b"}}""");
        Assert.Equal(2, writes.Groups.Count);
        Assert.Equal(["1", "2"], writes.Calls.Select(static c => ((JsonElement)c.Arguments!["id"]!).GetString()));
    }

    [Fact(Timeout = 60_000)]
    public async Task AFailedStep_SkipsItsDependents_AndLaterWrites()
    {
        var (result, scope) = await RunAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"b"}},{"id":"r","call":"SearchIssues","args":{"query":"q"}}""",
            (call, _) => Task.FromResult(call.Arguments!.ContainsKey("id") && FakePlanScope.Arg(call, "id") == "\"1\""
                ? FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed("boom"), "it broke")
                : Default(call, default).Result));

        Assert.Equal("partial", result.GetProperty("status").GetString());
        Assert.Equal("failed", Status(result, "w1"));
        Assert.Equal("it broke", Step(result, "w1").GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("skipped", Status(result, "w2"));
        Assert.Equal("dependency_failed", Reason(result, "w2"));
        Assert.Equal("succeeded", Status(result, "r"));
        Assert.DoesNotContain(scope.Calls, static c => c.Arguments!.ContainsKey("id") && FakePlanScope.Arg(c, "id") == "\"2\"");
    }

    [Fact(Timeout = 60_000)]
    public async Task AContinueStep_IsReadByItsDependents_AsItsError()
    {
        var (result, scope) = await RunAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"},"onError":"continue"},"""
            + """{"id":"w2","call":"AddComment","args":{"id":"${w1.error.code}","text":"${w1.error.message}"}}""",
            (call, _) => Task.FromResult(call.Arguments!.ContainsKey("id") && FakePlanScope.Arg(call, "id") == "\"1\""
                ? FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "it broke")
                : Default(call, default).Result));

        Assert.Equal("failed", Status(result, "w1"));
        Assert.Equal("succeeded", Status(result, "w2"));
        var second = scope.Calls.Last();
        Assert.Equal("error", ((JsonElement)second.Arguments!["id"]!).GetString());
        Assert.Equal("it broke", ((JsonElement)second.Arguments!["text"]!).GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task Choose_RunsTheFirstTrueBranch_OrOtherwise_AndAReaderOfAnUnrunBranchIsSkipped()
    {
        const string Branches = """
            {"id":"build","call":"GetBuildStatus","args":{"buildId":"b"}},
            {"id":"pick","choose":[
              {"when":{"equals":["${build.status}","Failed"]},"steps":[{"id":"logs","call":"GetBuildLogs","args":{"buildId":"b"}}]},
              {"when":{"equals":["${build.status}","Succeeded"]},"steps":[{"id":"tests","call":"GetTestResults","args":{"buildId":"b"}}]},
              {"otherwise":true,"steps":[{"id":"never","call":"SearchIssues","args":{"query":"q"}}]}]},
            {"id":"after","call":"AddComment","args":{"id":"a","text":"${logs.text}"}}
            """;
        var (result, scope) = await RunAsync(Branches);

        Assert.Equal(1, Step(result, "pick").GetProperty("branch").GetInt32());
        Assert.Equal("succeeded", Status(result, "tests"));
        Assert.Equal("skipped", Status(result, "logs"));
        Assert.Equal("condition_false", Reason(result, "logs"));
        Assert.Equal("skipped", Status(result, "never"));
        Assert.Equal("skipped", Status(result, "after"));
        Assert.DoesNotContain(scope.Calls, static c => c.Name == "AddComment");

        var (otherwise, _) = await RunAsync(Branches, (call, _) => Task.FromResult(call.Name == "GetBuildStatus"
            ? FakePlanScope.Ok(call, """{"status":"Other"}""") : Default(call, default).Result));
        Assert.Equal(2, Step(otherwise, "pick").GetProperty("branch").GetInt32());
        Assert.Equal("succeeded", Status(otherwise, "never"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AGroup_ReportsItsStepsInTheFlatList_AndItsResultIsItsLastSteps()
    {
        var (result, scope) = await RunAsync(
            """{"id":"g","steps":[{"id":"a","call":"SearchIssues","args":{"query":"q"}},{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"}}]},"""
            + """{"call":"AddComment","args":{"id":"${g.status}","text":"t"}}""");

        Assert.Equal("succeeded", Status(result, "g"));
        Assert.Equal("succeeded", Status(result, "a"));
        Assert.Equal("Succeeded", ((JsonElement)scope.Calls.Last().Arguments!["id"]!).GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task ADataStep_PipesTheListThroughItsOperationsInOrder()
    {
        var (result, scope) = await RunAsync(
            """{"id":"open","call":"SearchIssues","args":{"query":"q"}},"""
            + """{"id":"top","from":"${open.items}","filter":{"contains":["${item.labels}","bug"]},"sort":"-title","take":5,"pick":["id","title"],"show":true},"""
            + """{"id":"n","from":"${open.items}","count":true,"show":true},"""
            + """{"id":"ids","from":"${open.items}","skip":1,"pick":"id","show":true}""");

        Assert.Equal("""[{"id":"i1","title":"Login"},{"id":"i3","title":"Crash"}]""".Replace("i1\",\"title\":\"Login\"},{\"id\":\"i3\",\"title\":\"Crash","i1\",\"title\":\"Login\"},{\"id\":\"i3\",\"title\":\"Crash"),
            Step(result, "top").GetProperty("output").GetRawText());
        Assert.Equal("3", Step(result, "n").GetProperty("output").GetRawText());
        Assert.Equal("""["i2","i3"]""", Step(result, "ids").GetProperty("output").GetRawText());
        Assert.Single(scope.Groups);
    }

    [Fact(Timeout = 60_000)]
    public async Task AValueStep_ComputesItsExpression()
    {
        var (result, _) = await RunAsync(
            """{"id":"open","call":"SearchIssues","args":{"query":"q"}},{"id":"more","value":{"add":["${open.total}",1]},"show":true},{"id":"lit","value":"plain","show":true}""");

        Assert.Equal("4", Step(result, "more").GetProperty("output").GetRawText());
        Assert.Equal("\"plain\"", Step(result, "lit").GetProperty("output").GetRawText());
    }

    [Fact(Timeout = 60_000)]
    public async Task Show_SelectsFields_AndAStepWithoutItReturnsOnlyItsStatus()
    {
        var (result, _) = await RunAsync(
            """{"id":"open","call":"SearchIssues","args":{"query":"q"},"show":["total","items.0.id"]},{"id":"build","call":"GetBuildStatus","args":{"buildId":"b"}},"""
            + """{"id":"list","from":"${open.items}","take":2,"show":["id"]}""");

        // A path with an index keeps its nesting, the index a key under its list.
        Assert.Equal("""{"total":3,"items":{"0":{"id":"i1"}}}""", Step(result, "open").GetProperty("output").GetRawText());
        Assert.False(Step(result, "build").TryGetProperty("output", out _));
        Assert.Equal("""[{"id":"i1"},{"id":"i2"}]""", Step(result, "list").GetProperty("output").GetRawText());
    }

    [Fact(Timeout = 60_000)]
    public async Task ATimeoutOfOneCall_DoesNotCancelItsSiblings()
    {
        var (result, scope) = await RunAsync(
            """{"id":"slow","call":"SearchIssues","args":{"query":"q"},"timeout":"1s"},{"id":"fast","call":"GetBuildStatus","args":{"buildId":"b"}}""",
            async (call, token) =>
            {
                if (call.Name == "SearchIssues")
                    await Task.Delay(2500, CancellationToken.None);
                return Default(call, token).Result;
            });

        Assert.Equal("failed", Status(result, "slow"));
        Assert.Equal("succeeded", Status(result, "fast"));
        Assert.Single(scope.Groups);
    }

    [Fact(Timeout = 60_000)]
    public async Task ADeniedCall_IsAFailedStepWithItsReason()
    {
        var (result, _) = await RunAsync(
            Write,
            (call, _) => Task.FromResult(FakePlanScope.Fail(call, FunctionInvocationOutcome.Denied("permission_denied"), "The user refused.")));

        Assert.Equal("failed", Status(result, "steps[0]"));
        Assert.Equal("permission_denied", Step(result, "steps[0]").GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("failed", result.GetProperty("status").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task References_KeepTheirTypeAsAWholeValue_AndAreTextInsideText()
    {
        var (_, scope) = await RunAsync(
            """{"id":"open","call":"SearchIssues","args":{"query":"q"}},"""
            + """{"call":"SetLabels","args":{"id":"${open.items.0.id}: ${open.total} open $${x}","labels":"${open.items.0.labels}","priority":"${open.total}"}}""");

        var set = scope.Calls.Last();
        Assert.Equal("i1: 3 open ${x}", ((JsonElement)set.Arguments!["id"]!).GetString());
        Assert.Equal("""["bug"]""", ((JsonElement)set.Arguments!["labels"]!).GetRawText());
        Assert.Equal(JsonValueKind.Number, ((JsonElement)set.Arguments!["priority"]!).ValueKind);
    }

    [Fact(Timeout = 60_000)]
    public async Task BoundArguments_AreCheckedAgainstTheTool_BeforeAnyCall()
    {
        // A list of issues is a list, as labels take, so the plan check lets it through; labels are text and the issues are objects.
        var (result, scope) = await RunAsync(
            """{"id":"open","call":"SearchIssues","args":{"query":"q"}},{"id":"bad","call":"SetLabels","args":{"id":"x","labels":"${open.items}"}}""");

        Assert.Equal("failed", Status(result, "bad"));
        Assert.Equal("invalid_arguments", Reason(result, "bad"));
        Assert.DoesNotContain(scope.Calls, static c => c.Name == "SetLabels");
    }

    [Fact(Timeout = 60_000)]
    public async Task AReaderOfASkippedStep_IsSkippedWithoutEvaluatingItsCondition()
    {
        var (result, scope) = await RunAsync(
            """{"id":"build","call":"GetBuildStatus","args":{"buildId":"b"},"when":{"equals":[1,2]}},"""
            + """{"id":"next","call":"AddComment","args":{"id":"a","text":"t"},"when":{"equals":["${build.status}","Succeeded"]}}""");

        Assert.Equal("condition_false", Reason(result, "build"));
        Assert.Equal("skipped", Status(result, "next"));
        Assert.Equal("dependency_skipped", Reason(result, "next"));
        Assert.Empty(scope.Calls);
    }

    [Fact(Timeout = 60_000)]
    public async Task ANestedStep_ReadsAnOuterStepThroughItsGraphsInput()
    {
        var (result, scope) = await RunAsync(
            """{"id":"open","call":"SearchIssues","args":{"query":"q"}},{"steps":[{"when":{"gt":["${open.total}",1]},"call":"AddComment","args":{"id":"${open.items.0.id}","text":"t"}}]}""");

        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("i1", ((JsonElement)scope.Calls.Last().Arguments!["id"]!).GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task AnEach_SubmitsItsItemsAsGroupsOfKindEachItems_AndReportsItsIterations()
    {
        var (result, scope) = await RunAsync(
            """{"id":"open","call":"SearchIssues","args":{"query":"q"}},"""
            + """{"id":"st","each":"${open.items}","as":"issue","call":"GetBuildStatus","args":{"buildId":"${issue.id}"},"show":["status"]}""");

        Assert.True(result.GetProperty("status").GetString() == "completed", result.GetRawText());
        Assert.Equal(3, scope.Groups.Count(static g => g.Kind == InvocationGroupKind.EachItems));
        Assert.Equal(["0", "1", "2"], scope.Groups.Where(static g => g.Kind == InvocationGroupKind.EachItems).Select(static g => g.Links![0]!.ItemId).Order());
        var iterations = Step(result, "st").GetProperty("iterations");
        Assert.Equal(3, iterations.GetProperty("count").GetInt32());
        Assert.Equal(0, iterations.GetProperty("failed").GetArrayLength());
    }

    [Fact(Timeout = 60_000)]
    public async Task AFailedItem_IsNullAtItsIndex_AndListedInTheIterations()
    {
        var (result, _) = await RunAsync(
            """{"id":"open","call":"SearchIssues","args":{"query":"q"}},"""
            + """{"id":"st","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}},{"id":"all","from":"${st}","count":true,"show":true}""",
            (call, token) => Task.FromResult(call.Name == "GetBuildStatus" && FakePlanScope.Arg(call, "buildId") == "\"i2\""
                ? FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "nope")
                : Default(call, token).Result));

        Assert.Equal("failed", Status(result, "st"));
        Assert.Equal([1], Step(result, "st").GetProperty("iterations").GetProperty("failed").EnumerateArray().Select(static e => e.GetInt32()));
    }

    [Fact(Timeout = 60_000)]
    public async Task ARepeat_RunsUntilItsConditionHolds_AndReportsTheRuns()
    {
        var runs = 0;
        var (result, scope) = await RunAsync(
            """{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":5}}""",
            (call, _) => Task.FromResult(FakePlanScope.Ok(call, Interlocked.Increment(ref runs) is var n && n < 3 ? $$"""{"status":"Running","n":{{n}}}""" : """{"status":"Succeeded"}""")));

        Assert.Equal("succeeded", Status(result, "poll"));
        Assert.Equal(3, Step(result, "poll").GetProperty("iterations").GetProperty("count").GetInt32());
        Assert.Equal([0, 1, 2], scope.Groups.Select(static g => g.Links![0]!.Attempt).Order());
    }

    [Fact(Timeout = 60_000)]
    public async Task AnInterruptedCall_EndsThePlan_AndTheStepsNotStartedAreNotRun()
    {
        var (result, scope) = await RunAsync(
            """{"id":"w1","call":"AddComment","args":{"id":"1","text":"a"}},{"id":"w2","call":"AddComment","args":{"id":"2","text":"b"}}""",
            (call, _) => Task.FromResult(FakePlanScope.Fail(call, FunctionInvocationOutcome.Interrupted("permission_rejected"), "The turn was interrupted.")));

        Assert.Equal("cancelled", result.GetProperty("status").GetString());
        Assert.Equal("failed", Status(result, "w1"));
        Assert.Equal("not_run", Status(result, "w2"));
        Assert.Single(scope.Groups);
    }

    [Fact(Timeout = 60_000)]
    public async Task APlanThatHasEndedIsNotAdmitted()
    {
        var scope = new FakePlanScope(Default);
        var plan = ToolGraphCompilerHarness.Plan("""{"id":"a","call":"SearchIssues","args":{"query":"x"}}""");
        var result = (await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope, new ToolGraphRunOptions { IsTerminated = static () => true })).ToJson();

        Assert.Equal("not_run", Status(result, "a"));
        Assert.Empty(scope.Groups);
    }
}
