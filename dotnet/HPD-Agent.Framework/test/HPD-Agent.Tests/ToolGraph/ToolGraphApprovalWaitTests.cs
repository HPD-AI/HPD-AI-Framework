using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// 048 step 6.7b: the plan's deadline does not run while a call of the plan waits for an approval (unless
/// <see cref="ToolGraphSettings.CountApprovalWaits"/>), several concurrent waits pause it once, the calls' own timeouts are not
/// affected, and a background plan shows <c>InputRequired</c> while it waits.
/// </summary>
public sealed class ToolGraphApprovalWaitTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    // ── The deadline and the waits (no runtime) ──────────────────────────────

    [Fact]
    public void ThePausedDeadlineKeepsItsRemainingTime()
    {
        var clock = new PlanClock();
        using var deadline = new ToolGraphDeadline(TimeSpan.FromMilliseconds(600), CancellationToken.None, time: clock);

        clock.Advance(TimeSpan.FromMilliseconds(200));
        deadline.Pause();
        deadline.Pause();
        clock.Advance(TimeSpan.FromMilliseconds(900));
        Assert.False(deadline.Token.IsCancellationRequested);

        deadline.Resume();
        deadline.Resume();
        clock.Advance(TimeSpan.FromMilliseconds(399));
        Assert.False(deadline.Token.IsCancellationRequested);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(deadline.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task TheDeadlineRunsOnTheSystemClockByDefault()
    {
        using var deadline = new ToolGraphDeadline(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        var expired = new TaskCompletionSource();
        await using var _ = deadline.Token.Register(expired.SetResult);

        await expired.Task.WaitAsync(Limit);
    }

    [Fact]
    public async Task TheCallersTokenCancelsTheDeadlineToken()
    {
        using var caller = new CancellationTokenSource();
        using var deadline = new ToolGraphDeadline(TimeSpan.FromMinutes(5), caller.Token);
        await caller.CancelAsync();

        Assert.True(deadline.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task SeveralOpenWaitsPauseOnce_AndTheLastEndResumes_AndTheOperationFollowsTheOpenCount()
    {
        var shown = new List<bool>();
        using var deadline = new ToolGraphDeadline(TimeSpan.FromMinutes(5), CancellationToken.None);
        var waits = new ToolGraphApprovalWaits(deadline, open => { lock (shown) shown.Add(open); return ValueTask.CompletedTask; });

        await waits.ChangedAsync(true);
        await waits.ChangedAsync(true);
        await waits.ChangedAsync(false);
        Assert.Equal(1, waits.Open);
        await waits.ChangedAsync(false);
        await waits.ChangedAsync(false); // an end nobody started is ignored

        Assert.Equal(0, waits.Open);
        Assert.Equal([true, false], shown);
    }

    // ── A plan run with scripted calls ───────────────────────────────────────

    private const string PlanId = "plan-1";

    private static async Task<JsonElement> RunAsync(
        PlanClock clock, string steps, string tail, bool countWaits, Func<FakePlanScope, FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> answer)
    {
        FakePlanScope scope = null!;
        scope = new FakePlanScope((call, token) => answer(scope, call, token));
        var plan = ToolGraphCompilerHarness.Plan(steps, tail);
        var config = new ToolGraphSettings { CountApprovalWaits = countWaits };
        var result = await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope,
            new ToolGraphRunOptions { PlanId = PlanId, Compile = new ToolGraphCompileOptions { Config = config }, Time = clock }).WaitAsync(Limit);
        return result.ToJson();
    }

    // A call that waits for an approval for `wait`, then answers.
    private static async Task<ToolInvocationResult> WaitingCallAsync(PlanClock clock, FakePlanScope scope, FunctionCallContent call, TimeSpan wait, CancellationToken token)
    {
        await using (await scope.Waits.EnterAsync(PlanId))
            clock.Spend(wait, token);
        return FakePlanScope.Ok(call, """{"status":"Succeeded","url":"u"}""");
    }

    [Fact(Timeout = 60_000)]
    public async Task AWaitLongerThanThePlanTimeout_DoesNotCount_ByDefault()
    {
        var clock = new PlanClock();
        var result = await RunAsync(clock, """{"id":"a","call":"GetBuildStatus","args":{"buildId":"b"}}""", ",\"timeout\":\"1s\"", countWaits: false,
            (scope, call, token) => WaitingCallAsync(clock, scope, call, TimeSpan.FromMilliseconds(1800), token));

        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.False(result.TryGetProperty("reason", out var reason) && reason.GetString() == "timeout");
        Assert.Equal(TimeSpan.FromMilliseconds(1800), clock.Elapsed);
    }

    [Fact(Timeout = 60_000)]
    public async Task AWaitLongerThanThePlanTimeout_TimesThePlanOut_WhenWaitsCount()
    {
        var clock = new PlanClock();
        var result = await RunAsync(clock, """{"id":"a","call":"GetBuildStatus","args":{"buildId":"b"}}""", ",\"timeout\":\"1s\"", countWaits: true,
            (scope, call, token) => WaitingCallAsync(clock, scope, call, TimeSpan.FromSeconds(10), token));

        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        Assert.Equal("failed", result.GetProperty("status").GetString());
        var step = result.GetProperty("steps").EnumerateArray().Single();
        Assert.Equal("timeout", step.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task RunningTimeAfterAWaitStillCounts_AndTimesThePlanOut()
    {
        // 1 s of running time; a 1.5 s wait pauses the clock, then the second step runs: the plan times out in it once
        // it has run for the 1 s, not before.
        var clock = new PlanClock();
        var result = await RunAsync(clock,
            """{"id":"a","call":"GetBuildStatus","args":{"buildId":"b"}},{"id":"b","call":"GetTestResults","args":{"buildId":"b"},"after":["a"]}""",
            ",\"timeout\":\"1s\"", countWaits: false,
            async (scope, call, token) =>
            {
                if (call.Name == "GetBuildStatus")
                    return await WaitingCallAsync(clock, scope, call, TimeSpan.FromMilliseconds(1500), token);
                clock.Spend(TimeSpan.FromMilliseconds(999), token);
                clock.Spend(TimeSpan.FromMilliseconds(1), token);
                return FakePlanScope.Ok(call, """{"passed":1,"failed":0}""");
            });

        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        var steps = result.GetProperty("steps").EnumerateArray().ToDictionary(step => step.GetProperty("id").GetString()!);
        Assert.Equal("succeeded", steps["a"].GetProperty("status").GetString());
        Assert.Equal("failed", steps["b"].GetProperty("status").GetString());
        Assert.Equal("timeout", steps["b"].GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(TimeSpan.FromMilliseconds(2500), clock.Elapsed);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false, "completed")]
    [InlineData(true, "timeout")]
    public async Task TwoOverlappingWaits_PauseTheClockUntilTheLastOneEnds(bool countWaits, string expected)
    {
        // a waits 0 to 1.0 s, b waits 0.5 to 1.6 s: the clock is paused from 0 to 1.6 s (the last end). Then c runs 0.5 s of the
        // 1 s the plan has. A clock resumed at the first end (1.0 s) would have 0.6 + 0.5 s of running time and time out.
        var clock = new PlanClock();
        var (aWaits, bWaits, aEnded) = (new TaskCompletionSource(), new TaskCompletionSource(), new TaskCompletionSource());
        var result = await RunAsync(clock,
            """{"id":"a","call":"GetBuildStatus","args":{"buildId":"a"}},{"id":"b","call":"GetTestResults","args":{"buildId":"b"}},"""
            + """{"id":"c","call":"GetBuildLogs","args":{"buildId":"c"},"after":["a","b"]}""",
            ",\"timeout\":\"1s\"", countWaits,
            async (scope, call, token) =>
            {
                switch (call.Name)
                {
                    case "GetBuildStatus":
                        await using (await scope.Waits.EnterAsync(PlanId))
                        {
                            aWaits.SetResult();
                            await bWaits.Task.WaitAsync(token);
                            clock.Spend(TimeSpan.FromMilliseconds(500), token);
                        }
                        aEnded.SetResult();
                        return FakePlanScope.Ok(call, """{"status":"Succeeded","url":"u"}""");
                    case "GetTestResults":
                        await aWaits.Task.WaitAsync(token);
                        clock.Spend(TimeSpan.FromMilliseconds(500), token);
                        await using (await scope.Waits.EnterAsync(PlanId))
                        {
                            bWaits.SetResult();
                            await aEnded.Task.WaitAsync(token);
                            clock.Spend(TimeSpan.FromMilliseconds(600), token);
                        }
                        return FakePlanScope.Ok(call, """{"passed":1,"failed":0}""");
                    default:
                        clock.Spend(TimeSpan.FromMilliseconds(500), token);
                        return FakePlanScope.Ok(call, """{"text":"log"}""");
                }
            });

        if (expected == "completed")
            Assert.Equal("completed", result.GetProperty("status").GetString());
        else
            Assert.Equal("timeout", result.GetProperty("reason").GetString());
    }

    // ── A real runtime: approvals, per-call timeouts, the operation ──────────

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForegroundPlan_ApprovalLongerThanThePlanTimeout(bool countWaits)
    {
        var ran = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan("""{"steps":[{"id":"a","call":"Guarded","args":{"text":"x"}}],"timeout":"1s"}"""));
        client.EnqueueTextResponse("done");
        await using var world = await World.BuildAsync(client, [GuardedTool(ran)], countWaits);
        using var approver = world.Approver(TimeSpan.FromMilliseconds(2000));

        var result = await world.RunAsync("go");

        using var summary = JsonDocument.Parse(ToolResultText(result, "g1"));
        if (countWaits)
        {
            Assert.Equal("timeout", summary.RootElement.GetProperty("reason").GetString());
            Assert.Empty(ran);
        }
        else
        {
            Assert.Equal("completed", summary.RootElement.GetProperty("status").GetString());
            Assert.Equal(["x"], ran);
        }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundPlan_ApprovalLongerThanThePlanTimeout_AndTheOperationShowsInputRequiredWhileItWaits(bool countWaits)
    {
        var ran = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"id":"a","call":"Guarded","args":{"text":"x"}}],"timeout":"1s"}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(client, [GuardedTool(ran)], countWaits);
        using var approver = world.Approver(delay: null);
        await world.RunAsync("go");
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;

        var request = await approver.NextAsync();
        await world.WaitForStatusAsync(id, AgentOperationProviderStatus.InputRequired);
        await Task.Delay(1800); // longer than the plan's second
        approver.Answer(request, allow: true);

        await world.WaitForTerminalAsync(id);
        var finished = world.Operation(id);
        Assert.True(finished.Completion is not null, $"{finished.ProviderStatus}: {finished.Failure?.Code} {finished.Failure?.Message}");
        using var summary = JsonDocument.Parse(finished.Completion!.Summary!);
        if (countWaits)
        {
            Assert.Equal("timeout", summary.RootElement.GetProperty("reason").GetString());
        }
        else
        {
            Assert.Equal(AgentOperationProviderStatus.Completed, world.Status(id));
            Assert.Equal("completed", summary.RootElement.GetProperty("status").GetString());
            Assert.Equal(["x"], ran);
        }
        // The operation went back to running after the wait (or finished): it is never left waiting.
        Assert.NotEqual(AgentOperationProviderStatus.InputRequired, world.Status(id));
    }

    [Fact(Timeout = 120_000)]
    public async Task ADeniedBackgroundApproval_ShowsRunningAgain_AndTheOperationFinishes()
    {
        var ran = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"id":"a","call":"Guarded","args":{"text":"x"}}]}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(client, [GuardedTool(ran)], countWaits: false);
        using var approver = world.Approver(delay: null);
        await world.RunAsync("go");
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;

        var request = await approver.NextAsync();
        await world.WaitForStatusAsync(id, AgentOperationProviderStatus.InputRequired);
        approver.Answer(request, allow: false);

        await world.WaitForTerminalAsync(id);
        Assert.Empty(ran);
        Assert.NotEqual(AgentOperationProviderStatus.InputRequired, world.Status(id));
    }

    [Fact(Timeout = 120_000)]
    public async Task TheStepsOwnTimeoutDoesNotCountTheApprovalWait_AndStillCutsASlowBody()
    {
        // Per-call timeout 300 ms. The guarded step's approval takes 1.2 s (admission is not under the timeout) and its body 100 ms;
        // a 900 ms step after it does time out.
        var ran = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"id":"a","call":"Guarded","args":{"text":"x"}},{"id":"b","call":"Wait","args":{"ms":900},"after":["a"],"onError":"continue"}]}"""));
        client.EnqueueTextResponse("done");
        await using var world = await World.BuildAsync(client, [GuardedTool(ran), WaitTool()], countWaits: false,
            configure: config => config.WithFunctionTimeout(TimeSpan.FromMilliseconds(300)));
        using var approver = world.Approver(TimeSpan.FromMilliseconds(1200));

        var result = await world.RunAsync("go");

        using var summary = JsonDocument.Parse(ToolResultText(result, "g1"));
        var steps = summary.RootElement.GetProperty("steps").EnumerateArray().ToDictionary(step => step.GetProperty("id").GetString()!);
        Assert.Equal("succeeded", steps["a"].GetProperty("status").GetString());
        Assert.Equal("failed", steps["b"].GetProperty("status").GetString());
        Assert.Equal("timeout", steps["b"].GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(["x"], ran);
    }

    // ── A plan that ends cancels the approvals its calls still have pending (6.7d) ──

    [Fact(Timeout = 120_000)]
    public async Task ForegroundDeadline_CancelsThePendingRequest_AndTheCallDoesNotRun()
    {
        var ran = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan("""{"steps":[{"id":"a","call":"Guarded","args":{"text":"x"}}],"timeout":"1s"}"""));
        client.EnqueueTextResponse("done");
        await using var world = await World.BuildAsync(client, [GuardedTool(ran)], countWaits: true);
        using var approver = world.Approver(delay: null);
        using var resolved = world.Resolutions();

        var result = await world.RunAsync("go");

        using var summary = JsonDocument.Parse(ToolResultText(result, "g1"));
        Assert.Equal("timeout", summary.RootElement.GetProperty("reason").GetString());
        var step = summary.RootElement.GetProperty("steps").EnumerateArray().Single();
        // A step cut while it ran is failed with code timeout (the same as a slow body); its call never started.
        Assert.Equal("failed", step.GetProperty("status").GetString());
        Assert.Equal("timeout", step.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("plan ended while waiting for approval", step.GetProperty("error").GetProperty("message").GetString());
        var cancelled = await resolved.NextAsync();
        Assert.Equal(PermissionGrantSource.Cancelled, cancelled.DecisionSource);
        Assert.Equal(PermissionDecisionKind.Deny, cancelled.DecisionKind);
        await Task.Delay(300); // the body would have run by now
        Assert.Empty(ran);
        Assert.Equal(1, resolved.Count);
    }

    // A call that waits for an approval until the plan ends: the wait's token tells it (what the permission request observes).
    private static async Task<ToolInvocationResult> PendingCallAsync(FakePlanScope scope, FunctionCallContent call, ConcurrentBag<string> cancelledWaits, CancellationToken token, Action? waiting = null)
    {
        await using var wait = await scope.Waits.EnterAsync(PlanId, call.CallId);
        waiting?.Invoke();
        try
        {
            await Task.Delay(Timeout.Infinite, wait!.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested || wait!.Token.IsCancellationRequested)
        {
            cancelledWaits.Add(call.CallId);
        }
        return FakePlanScope.Ok(call, """{"status":"Succeeded","url":"u"}""");
    }

    /// <summary>Ends a plan with a time limit of one second: its time runs out, or its caller cancels it.</summary>
    private static void EndPlan(string how, PlanClock clock, CancellationTokenSource caller)
    {
        if (how == "deadline")
            clock.Advance(TimeSpan.FromSeconds(1));
        else
            caller.Cancel();
    }

    [Theory(Timeout = 60_000)]
    [InlineData("deadline")]
    [InlineData("caller")]
    public async Task OverlappingPendingWaits_AreAllCancelled_WhenThePlanEnds(string how)
    {
        var cancelledWaits = new ConcurrentBag<string>();
        using var caller = new CancellationTokenSource();
        FakePlanScope scope = null!;
        var clock = new PlanClock();
        var waits = 0;
        scope = new FakePlanScope((call, token) => PendingCallAsync(scope, call, cancelledWaits, token, () =>
        {
            if (Interlocked.Increment(ref waits) == 2)
                _ = Task.Run(() => EndPlan(how, clock, caller));
        }));
        var plan = ToolGraphCompilerHarness.Plan(
            """{"id":"a","call":"GetBuildStatus","args":{"buildId":"a"}},{"id":"b","call":"GetTestResults","args":{"buildId":"b"}}""",
            how == "deadline" ? ",\"timeout\":\"1s\"" : "");
        var config = new ToolGraphSettings { CountApprovalWaits = how == "deadline" };

        var result = await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope,
            new ToolGraphRunOptions { PlanId = PlanId, Time = clock, Compile = new ToolGraphCompileOptions { Config = config } }, caller.Token).WaitAsync(Limit);

        Assert.Equal(how == "deadline" ? "timeout" : "cancelled", result.ToJson().GetProperty("reason").GetString());
        await Task.Delay(100);
        Assert.Equal(2, cancelledWaits.Count);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("deadline", "timeout")]
    [InlineData("caller", "cancelled")]
    public async Task AStepCutWhileItWaitsForAnApproval_SaysThePlanEndedWhileWaiting_AndAStepThatDidNotWaitDoesNot(string how, string code)
    {
        // a waits for an approval until the plan ends; b is running its body (no wait) when it ends.
        using var caller = new CancellationTokenSource();
        var clock = new PlanClock();
        var running = 0;
        void Runs()
        {
            if (Interlocked.Increment(ref running) == 2)
                _ = Task.Run(() => EndPlan(how, clock, caller));
        }
        FakePlanScope scope = null!;
        scope = new FakePlanScope(async (call, token) =>
        {
            if (call.Name == "GetBuildStatus")
                return await PendingCallAsync(scope, call, new ConcurrentBag<string>(), token, Runs);
            Runs();
            await Task.Delay(Timeout.Infinite, token);
            return FakePlanScope.Ok(call, "{}");
        });
        var plan = ToolGraphCompilerHarness.Plan(
            """{"id":"a","call":"GetBuildStatus","args":{"buildId":"a"}},{"id":"b","call":"GetTestResults","args":{"buildId":"b"}}""",
            how == "deadline" ? ",\"timeout\":\"1s\"" : "");
        var config = new ToolGraphSettings { CountApprovalWaits = how == "deadline" };

        var result = (await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, scope,
            new ToolGraphRunOptions { PlanId = PlanId, Time = clock, Compile = new ToolGraphCompileOptions { Config = config } }, caller.Token).WaitAsync(Limit)).ToJson();

        var steps = result.GetProperty("steps").EnumerateArray().ToDictionary(step => step.GetProperty("id").GetString()!);
        foreach (var id in new[] { "a", "b" })
        {
            Assert.Equal("failed", steps[id].GetProperty("status").GetString());
            Assert.Equal(code, steps[id].GetProperty("error").GetProperty("code").GetString());
        }
        Assert.Equal("plan ended while waiting for approval", steps["a"].GetProperty("error").GetProperty("message").GetString());
        Assert.NotEqual("plan ended while waiting for approval", steps["b"].GetProperty("error").GetProperty("message").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task AWaitOfAnEndedPlanIsNotCancelled_WhenThePlanIsStillRunningItsOtherSteps()
    {
        // The token only fires when the plan ends: a wait that is answered first never sees it.
        var cancelledWaits = new ConcurrentBag<string>();
        var clock = new PlanClock();
        var result = await RunAsync(clock, """{"id":"a","call":"GetBuildStatus","args":{"buildId":"b"}}""", ",\"timeout\":\"20s\"", countWaits: true,
            async (scope, call, token) =>
            {
                await using (var wait = await scope.Waits.EnterAsync(PlanId))
                {
                    await Task.Delay(300, token);
                    if (wait!.Token.IsCancellationRequested) cancelledWaits.Add(call.CallId);
                }
                return FakePlanScope.Ok(call, """{"status":"Succeeded","url":"u"}""");
            });

        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Empty(cancelledWaits);
    }

    [Fact(Timeout = 120_000)]
    public async Task BackgroundDeadline_CancelsThePendingRequest_AndTheCallDoesNotRun()
    {
        var ran = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"id":"a","call":"Guarded","args":{"text":"x"}}],"timeout":"1s"}""", "background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(client, [GuardedTool(ran)], countWaits: true);
        using var approver = world.Approver(delay: null);
        using var resolved = world.Resolutions();
        await world.RunAsync("go");
        var id = Assert.Single(world.Runtime.ListOperations()).OperationId;

        await approver.NextAsync();
        await world.WaitForTerminalAsync(id);

        Assert.Equal(PermissionGrantSource.Cancelled, (await resolved.NextAsync()).DecisionSource);
        using var summary = JsonDocument.Parse(world.Operation(id).Completion!.Summary!);
        Assert.Equal("timeout", summary.RootElement.GetProperty("reason").GetString());
        await Task.Delay(300);
        Assert.Empty(ran);
    }

    [Fact(Timeout = 120_000)]
    public async Task AnAnswerBeforeThePlanEnds_IsUnaffected_AndNothingIsCancelled()
    {
        var ran = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan("""{"steps":[{"id":"a","call":"Guarded","args":{"text":"x"}},{"id":"b","call":"Guarded","args":{"text":"y"}}],"timeout":"20s"}"""));
        client.EnqueueTextResponse("done");
        await using var world = await World.BuildAsync(client, [GuardedTool(ran)], countWaits: true);
        using var approver = world.Approver(TimeSpan.FromMilliseconds(200));
        using var resolved = world.Resolutions();

        var result = await world.RunAsync("go");

        using var summary = JsonDocument.Parse(ToolResultText(result, "g1"));
        Assert.Equal("completed", summary.RootElement.GetProperty("status").GetString());
        Assert.Equal(["x", "y"], ran.Order().ToArray());
        await Task.Delay(200);
        Assert.DoesNotContain(resolved.All, evt => evt.DecisionSource == PermissionGrantSource.Cancelled);
    }

    [Fact(Timeout = 120_000)]
    public async Task OverlappingWaits_OneAnswered_TheOtherCancelledWhenThePlanEnds()
    {
        var ran = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan(
            """{"steps":[{"id":"a","call":"Guarded","args":{"text":"x"}},{"id":"b","call":"Guarded","args":{"text":"y"}}],"timeout":"2s"}"""));
        client.EnqueueTextResponse("done");
        await using var world = await World.BuildAsync(client, [GuardedTool(ran)], countWaits: true);
        using var approver = world.Approver(delay: null);
        using var resolved = world.Resolutions();
        var run = world.RunAsync("go");

        var first = await approver.NextAsync();
        await Task.Delay(100);
        approver.Answer(first, allow: true); // one request is answered; the other one stays pending
        var result = await run;

        using var summary = JsonDocument.Parse(ToolResultText(result, "g1"));
        Assert.Equal("timeout", summary.RootElement.GetProperty("reason").GetString());
        await Task.Delay(300);
        Assert.Single(ran);
        Assert.Single(resolved.All, evt => evt.DecisionSource == PermissionGrantSource.Cancelled);
        Assert.Single(resolved.All, evt => evt.DecisionKind == PermissionDecisionKind.Allow);
    }

    [Fact(Timeout = 120_000)]
    public async Task ADenyBeforeThePlanEnds_IsUnaffected()
    {
        var ran = new List<string>();
        var client = new FakeChatClient();
        client.EnqueueToolCall(ToolGraphTool.Name, "g1", Plan("""{"steps":[{"id":"a","call":"Guarded","args":{"text":"x"}}],"timeout":"20s"}"""));
        client.EnqueueTextResponse("done");
        await using var world = await World.BuildAsync(client, [GuardedTool(ran)], countWaits: true);
        using var approver = world.Approver(delay: null);
        using var resolved = world.Resolutions();
        var run = world.RunAsync("go");

        approver.Answer(await approver.NextAsync(), allow: false);
        await run;

        Assert.Empty(ran);
        Assert.DoesNotContain(resolved.All, evt => evt.DecisionSource == PermissionGrantSource.Cancelled);
    }

    private static AIFunction BoomTool() => HPDAIFunctionFactory.Create(
        async (_, _, ct) =>
        {
            await Task.Delay(300, ct);
            throw new InvalidOperationException("boom");
        },
        new HPDAIFunctionFactoryOptions
        {
            Name = "Boom",
            Description = "Fails.",
            FunctionPermission = new AIFunctionPermissionDeclaration { RequiresPermission = false, Authority = "function/Boom", Source = PermissionDeclarationSource.FrameworkDefault },
            SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone()
        });

    /// <summary>The permission resolutions the agent published.</summary>
    private sealed class ResolutionLog : IDisposable
    {
        private readonly List<PermissionResolvedEvent> _all = [];
        private readonly TaskCompletionSource<PermissionResolvedEvent> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly IDisposable _subscription;

        public ResolutionLog(Agent agent) => _subscription = agent.EventCoordinator.Subscribe<PermissionResolvedEvent>(evt =>
        {
            lock (_all) _all.Add(evt);
            _first.TrySetResult(evt);
            return ValueTask.CompletedTask;
        });

        public IReadOnlyList<PermissionResolvedEvent> All { get { lock (_all) return [.. _all]; } }
        public int Count => All.Count;
        public Task<PermissionResolvedEvent> NextAsync() => _first.Task.WaitAsync(Limit);
        public void Dispose() => _subscription.Dispose();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static Dictionary<string, object?> Plan(string json, string? mode = null)
    {
        var envelope = mode is null
            ? $$"""{"arguments":{{json}} }"""
            : $$$"""{"arguments":{{{json}}},"invocation":{"mode":"{{{mode}}}"}}""";
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(envelope)!.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
    }

    private static string ToolResultText(AgentTurnResult result, string callId) =>
        result.Events.OfType<ToolCallResultEvent>().Single(evt => evt.CallId == callId).Result.Text!;

    private static AIFunction GuardedTool(List<string> log) => HPDAIFunctionFactory.Create(
        async (args, _, ct) =>
        {
            await Task.Delay(100, ct);
            lock (log) log.Add(args["text"] is JsonElement element ? element.GetString()! : args["text"]!.ToString()!);
            return "ok";
        },
        new HPDAIFunctionFactoryOptions
        {
            Name = "Guarded",
            Description = "A guarded tool.",
            FunctionPermission = AIFunctionPermissionDeclaration.Required("Guarded"),
            SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""").RootElement.Clone()
        });

    private static AIFunction WaitTool() => HPDAIFunctionFactory.Create(
        async (args, _, ct) =>
        {
            var ms = args.TryGetValue("ms", out var value) ? Convert.ToInt32(value is JsonElement e ? e.GetInt32() : value) : 0;
            await Task.Delay(ms, ct);
            return "waited";
        },
        new HPDAIFunctionFactoryOptions
        {
            Name = "Wait",
            Description = "Waits.",
            FunctionPermission = new AIFunctionPermissionDeclaration { RequiresPermission = false, Authority = "function/Wait", Source = PermissionDeclarationSource.FrameworkDefault },
            SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{"ms":{"type":"integer"}},"required":["ms"]}""").RootElement.Clone()
        });

    /// <summary>Answers permission requests after a delay, or hands them to the test to answer.</summary>
    private sealed class ApproverHandle : IDisposable
    {
        private readonly Agent _agent;
        private readonly IDisposable _subscription;
        private readonly TaskCompletionSource<PermissionRequestEvent> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ApproverHandle(Agent agent, TimeSpan? delay)
        {
            _agent = agent;
            _subscription = agent.EventCoordinator.Subscribe<PermissionRequestEvent>(request =>
            {
                _first.TrySetResult(request);
                if (delay is { } wait)
                    _ = Task.Run(async () => { await Task.Delay(wait); Answer(request, allow: true); });
                return ValueTask.CompletedTask;
            });
        }

        public Task<PermissionRequestEvent> NextAsync() => _first.Task.WaitAsync(Limit);

        public void Answer(PermissionRequestEvent request, bool allow)
        {
            var choice = request.Choices.First(c => c.Kind == (allow ? PermissionDecisionKind.Allow : PermissionDecisionKind.Deny));
            _agent.AnswerRequestAsync(new PermissionResponseEvent(request.RequestId, request.SourceName, choice.Id)).GetAwaiter().GetResult();
        }

        public void Dispose() => _subscription.Dispose();
    }

    private sealed class World : IAsyncDisposable
    {
        private string _sessionId = "";
        private Agent _agent = null!;
        public AgentRuntime Runtime { get; private init; } = null!;

        public static async Task<World> BuildAsync(FakeChatClient client, AIFunction[] tools, bool countWaits, Action<AgentConfig>? configure = null)
        {
            var config = new AgentConfig { Name = "tg-wait" }.WithToolGraph(g => g with { CountApprovalWaits = countWaits });
            config.Clients = config.Clients with { Chat = new ChatClientSettings
            {
                Provider = new ProviderReference { Key = "test", Backend = "local", Authentication = new AnonymousProviderAuthentication() },
                ModelName = "test-model",
                Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat")
            } };
            config.MaxAgenticIterations = 10;
            foreach (var tool in tools)
                config.Functions.Add(tool);
            configure?.Invoke(config);
            var runtime = await new AgentRuntimeBuilder()
                .WithProviderRegistry(new TestProviderRegistry(client))
                .WithEventComposition(TestEventApplication.Composition)
                .WithPermissions()
                .AddAgent(config.Name, config).BuildAsync(CancellationToken.None);
            return new World { Runtime = runtime, _sessionId = (await runtime.CreateSessionAsync()).SessionId, _agent = await runtime.GetAgentAsync() };
        }

        public ApproverHandle Approver(TimeSpan? delay) => new(_agent, delay);

        public ResolutionLog Resolutions() => new(_agent);

        public Task<AgentTurnResult> RunAsync(string text) =>
            Runtime.RunAsync(text, _sessionId, cancellationToken: new CancellationTokenSource(Limit).Token);

        public AgentOperationSnapshot Operation(string id) => Runtime.ListOperations().Single(o => o.OperationId == id);

        public AgentOperationProviderStatus Status(string id) => Operation(id).ProviderStatus;

        public async Task WaitForStatusAsync(string id, AgentOperationProviderStatus status)
        {
            var deadline = DateTimeOffset.UtcNow + Limit;
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (Status(id) == status)
                    return;
                await Task.Delay(10);
            }
            throw new TimeoutException($"Operation {id} did not reach {status}; it is {Status(id)}.");
        }

        public async Task WaitForTerminalAsync(string id)
        {
            var deadline = DateTimeOffset.UtcNow + Limit;
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (Status(id) is AgentOperationProviderStatus.Completed or AgentOperationProviderStatus.Failed or AgentOperationProviderStatus.Cancelled)
                    return;
                await Task.Delay(10);
            }
            throw new TimeoutException($"Operation {id} did not finish.");
        }

        public ValueTask DisposeAsync() => Runtime.DisposeAsync();
    }
}
