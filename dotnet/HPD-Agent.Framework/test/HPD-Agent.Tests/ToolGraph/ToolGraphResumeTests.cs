using System.Text.Json;
using HPD.Agent.ToolGraph;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// 048 step 6.7c: a durable plan the process stopped carries on from its journals. The steps that settled are not run again, a step that
/// was running runs again only if its tool is idempotent (else it settles <c>effect_unknown</c>), and the result holds the steps from
/// before the stop and after it. A "stop" is the crash token of <see cref="DurablePlan"/>: the run ends at once, nothing is written after.
/// </summary>
public sealed class ToolGraphResumeTests
{
    private const string Open = """{"id":"open","call":"SearchIssues","args":{"query":"q"}}""";

    [Fact(Timeout = 120_000)]
    public async Task AStepThatSettled_IsNotRunAgain_AndItsResultFeedsTheStepsAfter()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(
            Open + ","
            + """{"id":"w","call":"AddComment","args":{"id":"${open.items[0].id}","text":"hello"},"after":["open"]},"""
            + """{"id":"x","call":"AddComment","args":{"id":"x","text":"${w.id}"},"after":["w"]}""",
            world.Answer((call, token) => call.Name == "AddComment" && PlanRun.Text(call, "id") == "x" ? hold.Wait(token) : Task.CompletedTask),
            crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        // open and w settled before the stop: they are not run again. x was running, its tool is not idempotent: it is not run again either.
        Assert.Equal(1, world.Count("SearchIssues"));
        Assert.Equal(1, world.Count("AddComment:i1"));
        Assert.Equal(1, world.Count("AddComment:x"));
        Assert.Equal("succeeded", PlanRun.Status(result, "open"));
        Assert.Equal("succeeded", PlanRun.Status(result, "w"));
        Assert.Equal("effect_unknown", PlanRun.Status(result, "x"));
        Assert.Equal("effect_unknown", PlanRun.Reason(result, "x"));
        Assert.Equal("effect_unknown", PlanRun.Code(result, "x"));
        Assert.Equal("partial", result.GetProperty("status").GetString());
    }

    [Fact(Timeout = 120_000)]
    public async Task AnIdempotentStepThatWasRunning_RunsAgainAsANewAttempt()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(
            Open + "," + """{"id":"b","call":"GetBuildStatusSafe","args":{"buildId":"b1"},"after":["open"],"show":["status"]}""",
            world.Answer((call, token) => call.Name == "GetBuildStatusSafe" ? hold.Wait(token) : Task.CompletedTask), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        var firstLink = world.LastScope!.Groups.SelectMany(static g => g.Links!).Single(static l => l!.StepId == "b");
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        Assert.True("completed" == result.GetProperty("status").GetString(), result.GetRawText());
        Assert.Equal(1, world.Count("SearchIssues"));
        Assert.Equal(2, world.Count("GetBuildStatusSafe:b1"));
        Assert.Equal("""{"status":"Succeeded"}""", PlanRun.Output(result, "b"));
        // The second run is a new attempt of the same step: the link says so, and the call has an id of its own.
        var secondLink = world.LastScope!.Groups.SelectMany(static g => g.Links!).Single(static l => l!.StepId == "b");
        Assert.Equal(firstLink!.Attempt + 1, secondLink!.Attempt);
        Assert.Equal(firstLink.PlanId, secondLink.PlanId);
    }

    [Fact(Timeout = 120_000)]
    public async Task AStepWhoseBodyNeverStarted_RunsAgainEvenIfItsToolIsNotIdempotent()
    {
        // The call was queued behind another when the process stopped (its step had started, its tool body had not): nothing took effect.
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(
            """{"id":"w","call":"AddComment","args":{"id":"w1","text":"a"}}""",
            world.Answer(),
            crash: crash.Token,
            scope: scope =>
            {
                scope.AutoStartBodies = false;
                scope.Before = async (_, token) => { await hold.Wait(token); };
            });
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);
        Assert.Equal(0, world.Count("AddComment:w1"));

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        Assert.True("completed" == result.GetProperty("status").GetString(), result.GetRawText());
        Assert.Equal(1, world.Count("AddComment:w1"));
        Assert.Equal("succeeded", PlanRun.Status(result, "w"));
    }

    [Fact(Timeout = 120_000)]
    public async Task InAnEach_DoneItemsAreNotRun_ARunningItemOfANonIdempotentToolIsEffectUnknown_PendingItemsRun()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(
            Open + "," + """{"id":"st","each":"${open.items}","call":"AddComment","args":{"id":"${item.id}","text":"t"},"show":true}""",
            world.Answer((call, token) => call.Name == "AddComment" && PlanRun.Text(call, "id") == "i2" ? hold.Wait(token) : Task.CompletedTask),
            crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);
        // Items of a state-changing step run one at a time, in order: i1 is done, i2 was running, i3 had not started.
        Assert.Equal(["SearchIssues", "AddComment:i1", "AddComment:i2"], world.Executions.ToArray());

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        Assert.Equal(["SearchIssues", "AddComment:i1", "AddComment:i2", "AddComment:i3"], world.Executions.ToArray());
        var step = PlanRun.Step(result, "st");
        Assert.Equal("failed", step.GetProperty("status").GetString());
        Assert.Equal("effect_unknown", PlanRun.Code(result, "st"));
        Assert.Equal(3, step.GetProperty("iterations").GetProperty("count").GetInt32());
        Assert.Equal(["1"], PlanRun.Failed(result, "st"));
    }

    [Fact(Timeout = 120_000)]
    public async Task InAnEach_AnIdempotentRunningItemRunsAgain()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(
            Open + "," + """{"id":"st","each":"${open.items}","call":"GetBuildStatusSafe","args":{"buildId":"${item.id}"},"show":["status"]}""",
            world.Answer((call, token) => call.Name == "GetBuildStatusSafe" && PlanRun.Text(call, "buildId") == "i2" ? hold.Wait(token) : Task.CompletedTask),
            crash: crash.Token);
        await DurablePlan.Held(hold, first);
        // The other items (read-only, so they run together) finish while i2 is held.
        await Task.Delay(500);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        Assert.True("completed" == result.GetProperty("status").GetString(), result.GetRawText());
        Assert.Equal(1, world.Count("GetBuildStatusSafe:i1"));
        Assert.Equal(2, world.Count("GetBuildStatusSafe:i2"));
        Assert.Equal(1, world.Count("GetBuildStatusSafe:i3"));
        Assert.Equal(3, PlanRun.Step(result, "st").GetProperty("iterations").GetProperty("count").GetInt32());
        Assert.Equal(3, PlanRun.Step(result, "st").GetProperty("iterations").GetProperty("succeeded").GetInt32());
    }

    [Fact(Timeout = 120_000)]
    public async Task ARepeat_KeepsItsIterationCount_AndTheRunInProgressRunsAgain()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        // Two runs say Running; the third is in progress when the process stops; the one after it (its replacement) says Succeeded.
        Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> polls = (call, _) => Task.FromResult(FakePlanScope.Ok(
            call, world.Count("GetBuildStatusSafe:b") >= 4 ? """{"status":"Succeeded","url":"u"}""" : $$"""{"status":"Running","url":"u{{world.Count("GetBuildStatusSafe:b")}}"}"""));
        var first = world.StartAsync(
            """{"id":"poll","call":"GetBuildStatusSafe","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":6},"show":["status"]}""",
            world.Answer((call, token) => world.Count("GetBuildStatusSafe:b") == 3 ? hold.Wait(token) : Task.CompletedTask, polls),
            crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(answer: polls)))).ToJson();

        Assert.True(PlanRun.Status(result, "poll") == "succeeded", result.GetRawText());
        Assert.Equal("until_held", PlanRun.Reason(result, "poll"));
        // Two runs before the stop, the run in progress (run again), and nothing repeated of the finished ones.
        Assert.Equal(4, world.Count("GetBuildStatusSafe:b"));
        Assert.Equal(3, PlanRun.Step(result, "poll").GetProperty("iterations").GetProperty("count").GetInt32());
        Assert.Equal("""{"status":"Succeeded"}""", PlanRun.Output(result, "poll"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AChoose_KeepsItsBranch_AndTheStepsOfTheOtherBranchDoNotRun()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var steps = Open + "," + """{"id":"c","choose":[{"when":{"gt":["${open.total}",1]},"steps":[{"id":"a","call":"AddComment","args":{"id":"a","text":"x"}}]},{"otherwise":true,"steps":[{"id":"b","call":"AddComment","args":{"id":"b","text":"x"}}]}]},"""
            + """{"id":"z","call":"SearchIssues","args":{"query":"after"},"after":["c"]}""";
        var first = world.StartAsync(steps, world.Answer((call, token) => call.Name == "AddComment" ? hold.Wait(token) : Task.CompletedTask), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        // The branch taken before the stop is the branch of the result; the condition was not read again (open did not run again).
        Assert.Equal(1, world.Count("SearchIssues"));
        Assert.Equal(0, PlanRun.Step(result, "c").GetProperty("branch").GetInt32());
        Assert.Equal("effect_unknown", PlanRun.Status(result, "a"));
        Assert.Equal(0, world.Count("AddComment:b"));
        Assert.Equal("skipped", PlanRun.Status(result, "b"));
        Assert.Equal("condition_false", PlanRun.Reason(result, "b"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AGroup_ResumesInsideItself_DoneStepsStayDone_AndTheOneRunningIsDecidedByItsTool()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var steps = """{"id":"g","steps":[{"id":"a","call":"AddComment","args":{"id":"a","text":"x"}},{"id":"b","call":"SetLabels","args":{"id":"b","labels":["x"]},"after":["a"]},{"id":"c","call":"NotifyTeam","args":{"message":"c"},"after":["b"]}]},"""
            + """{"id":"z","call":"SearchIssues","args":{"query":"z"},"after":["g"]}""";
        var first = world.StartAsync(steps, world.Answer((call, token) => call.Name == "SetLabels" ? hold.Wait(token) : Task.CompletedTask), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        Assert.Equal(1, world.Count("AddComment:a"));
        Assert.Equal(1, world.Count("SetLabels:b"));
        Assert.Equal(0, world.Count("NotifyTeam"));
        Assert.Equal("succeeded", PlanRun.Status(result, "a"));
        Assert.Equal("effect_unknown", PlanRun.Status(result, "b"));
        Assert.Equal("skipped", PlanRun.Status(result, "c"));
        Assert.Equal("effect_unknown", PlanRun.Status(result, "g"));
        Assert.Equal("skipped", PlanRun.Status(result, "z"));
        Assert.Equal(0, world.Count("SearchIssues:z"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AGroupWhoseRunningStepIsIdempotent_RunsThatStepAndFinishes()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var steps = """{"id":"g","steps":[{"id":"a","call":"AddComment","args":{"id":"a","text":"x"}},{"id":"b","call":"NotifyTeam","args":{"message":"b"},"after":["a"]}]},"""
            + """{"id":"z","call":"AddComment","args":{"id":"z","text":"${b.id}"},"after":["g"]}""";
        var first = world.StartAsync(steps, world.Answer((call, token) => call.Name == "NotifyTeam" ? hold.Wait(token) : Task.CompletedTask), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        Assert.True(result.GetProperty("status").GetString() == "completed", result.GetRawText());
        Assert.Equal(1, world.Count("AddComment:a"));
        Assert.Equal(2, world.Count("NotifyTeam"));
        Assert.Equal(1, world.Count("AddComment:z"));
    }

    [Fact(Timeout = 120_000)]
    public async Task APrimaryThatWasRunning_IsEffectUnknown_AndItsFallbackDoesNotRun()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var steps = """{"id":"w","call":"AddComment","args":{"id":"w1","text":"a"},"onError":{"fallback":[{"id":"fb","call":"SetLabels","args":{"id":"fb","labels":["x"]}}]}},"""
            + """{"id":"r","call":"SearchIssues","args":{"query":"${w.id}"}}""";
        var first = world.StartAsync(steps, world.Answer((call, token) => call.Name == "AddComment" ? hold.Wait(token) : Task.CompletedTask), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        // The primary may have taken effect: the fallback is not a second attempt at it.
        Assert.Equal("effect_unknown", PlanRun.Status(result, "w"));
        Assert.Equal(0, world.Count("SetLabels:fb"));
        Assert.Equal(1, world.Count("AddComment:w1"));
        Assert.Equal("skipped", PlanRun.Status(result, "r"));
        Assert.Equal("dependency_failed", PlanRun.Reason(result, "r"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AFallbackThatWasRunning_ResumesInsideTheFallback_WhereTheStepsThatDidNotRunAreTheOnesLeft()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var steps = """{"id":"w","call":"GetBuildStatusSafe","args":{"buildId":"p"},"onError":{"fallback":[{"id":"fb1","call":"GetBuildStatusSafe","args":{"buildId":"f1"}},{"id":"fb2","call":"NotifyTeam","args":{"message":"fb2"},"after":["fb1"]}]},"show":true},"""
            + """{"id":"r","call":"SearchIssues","args":{"query":"after"},"after":["w"]}""";
        Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> answer = (call, token) => Task.FromResult(call.Name == "GetBuildStatusSafe" && PlanRun.Text(call, "buildId") == "p" ? FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "boom") : PlanRun.Default(call, token).Result);
        var first = world.StartAsync(steps, world.Answer((call, token) => call.Name == "NotifyTeam" ? hold.Wait(token) : Task.CompletedTask, answer), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(answer: answer)))).ToJson();

        // The primary (idempotent) ran again and failed again; the fallback carried on from its journal: its first step is not run again.
        Assert.Equal(2, world.Count("GetBuildStatusSafe:p"));
        Assert.Equal(1, world.Count("GetBuildStatusSafe:f1"));
        Assert.True(world.Count("NotifyTeam") == 2, result.GetRawText());
        Assert.True(PlanRun.Status(result, "w") == "succeeded", result.GetRawText());
        Assert.Equal("fallback", PlanRun.Reason(result, "w"));
        Assert.Equal("error", PlanRun.Code(result, "w"));
        Assert.Equal("succeeded", PlanRun.Status(result, "fb1"));
        Assert.Equal("succeeded", PlanRun.Status(result, "fb2"));
        Assert.Equal("succeeded", PlanRun.Status(result, "r"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AStepWhoseFallbackHasANonIdempotentStep_IsOneUnit_EffectUnknownWhenItWasRunning()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var steps = """{"id":"w","call":"GetBuildStatusSafe","args":{"buildId":"p"},"onError":{"fallback":[{"id":"fb1","call":"AddComment","args":{"id":"fb1","text":"x"}}]}}""";
        Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> answer = (call, token) => Task.FromResult(call.Name == "GetBuildStatusSafe" ? FakePlanScope.Fail(call, FunctionInvocationOutcome.Failed(), "boom") : PlanRun.Default(call, token).Result);
        var first = world.StartAsync(steps, world.Answer((call, token) => call.Name == "AddComment" ? hold.Wait(token) : Task.CompletedTask, answer), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(answer: answer)))).ToJson();

        // The step and its fallback are one unit whose tools are not all idempotent: nothing in it runs again.
        Assert.Equal(1, world.Count("AddComment:fb1"));
        Assert.Equal(1, world.Count("GetBuildStatusSafe:p"));
        Assert.Equal("effect_unknown", PlanRun.Status(result, "w"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AStepWithOnErrorContinue_ThatIsEffectUnknown_LetsItsDependentsRunAndReadTheError()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var steps = """{"id":"w","call":"AddComment","args":{"id":"w1","text":"a"},"onError":"continue"},"""
            + """{"id":"r","call":"SetLabels","args":{"id":"${w.error.code}","labels":["x"]}}""";
        var first = world.StartAsync(steps, world.Answer((call, token) => call.Name == "AddComment" ? hold.Wait(token) : Task.CompletedTask), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        Assert.Equal("effect_unknown", PlanRun.Status(result, "w"));
        Assert.Equal("succeeded", PlanRun.Status(result, "r"));
        Assert.Equal(1, world.Count("SetLabels:effect_unknown"));
    }

    [Fact(Timeout = 120_000)]
    public async Task WhyStepsWereSkippedBeforeTheStop_IsStillInTheResult()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var steps = Open + "," + """{"id":"never","call":"SearchIssues","args":{"query":"n"},"when":{"gt":["${open.total}",10]}},"""
            + """{"id":"after","call":"SearchIssues","args":{"query":"n2"},"after":["never"]},"""
            + """{"id":"slow","call":"AddComment","args":{"id":"s","text":"x"},"after":["open"]}""";
        var first = world.StartAsync(steps, world.Answer((call, token) => call.Name == "AddComment" ? hold.Wait(token) : Task.CompletedTask), crash: crash.Token);
        await DurablePlan.Held(hold, first);
        await Task.Delay(300);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer()))).ToJson();

        Assert.Equal("skipped", PlanRun.Status(result, "never"));
        Assert.Equal("condition_false", PlanRun.Reason(result, "never"));
        Assert.Equal("skipped", PlanRun.Status(result, "after"));
        Assert.Equal("dependency_skipped", PlanRun.Reason(result, "after"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AnInterruptedPlan_StopsWhereItIs_ReportsInterrupted_AndCanBeResumedOnPurpose()
    {
        var world = new DurablePlan();
        var interrupt = true;
        var steps = """{"id":"a","call":"NotifyTeam","args":{"message":"a"}},"""
            + """{"id":"b","call":"AddComment","args":{"id":"b","text":"x"},"after":["a"]},"""
            + """{"id":"c","call":"SearchIssues","args":{"query":"c"},"after":["b"]}""";
        Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> answer = (call, token) =>
            Task.FromResult(call.Name == "AddComment" && interrupt ? FakePlanScope.Fail(call, FunctionInvocationOutcome.Interrupted("permission_rejected"), "rejected") : PlanRun.Default(call, token).Result);

        // The call b is interrupted before its body starts (a permission was refused): the plan reports it and stops.
        var first = (await DurablePlan.Within(world.StartAsync(steps, world.Answer(answer: answer), scope: scope => scope.AutoStartBodies = false))).ToJson();

        Assert.Equal("interrupted", first.GetProperty("reason").GetString());
        Assert.Equal("cancelled", first.GetProperty("status").GetString());
        Assert.Equal("not_run", PlanRun.Status(first, "c"));
        var ledger = await ToolGraphPlanLedger.OpenAsync(world.Store, DurablePlan.Operation);
        Assert.True(ledger!.Interrupted);
        Assert.False(ledger.Ended);

        // The host asks to carry on: the step that was interrupted is tried again (it asks its approval again), and the rest follows.
        interrupt = false;
        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(answer: answer)))).ToJson();

        Assert.True(result.GetProperty("status").GetString() == "completed", result.GetRawText());
        Assert.Equal(1, world.Count("NotifyTeam"));
        Assert.Equal(2, world.Count("AddComment:b"));
        Assert.Equal(1, world.Count("SearchIssues"));
        Assert.False((await ToolGraphPlanLedger.OpenAsync(world.Store, DurablePlan.Operation))!.Interrupted);
    }

    [Fact(Timeout = 120_000)]
    public async Task APlanThatEnded_OrWasCancelled_IsNeverResumed()
    {
        var world = new DurablePlan();
        using var cancel = new CancellationTokenSource();
        var hold = new DurablePlan.Hold();
        var running = world.StartAsync(Open + "," + """{"id":"w","call":"AddComment","args":{"id":"w","text":"x"},"after":["open"]}""",
            world.Answer((call, token) => call.Name == "AddComment" ? hold.Wait(token) : Task.CompletedTask), scope: null, cancellationToken: cancel.Token);
        await DurablePlan.Held(hold, running);
        await cancel.CancelAsync();
        var result = (await DurablePlan.Within(running)).ToJson();

        Assert.Equal("cancelled", result.GetProperty("status").GetString());
        var ledger = await ToolGraphPlanLedger.OpenAsync(world.Store, DurablePlan.Operation);
        Assert.True(ledger!.Ended);
        Assert.DoesNotContain(await ToolGraphPlanLedger.ListUnfinishedAsync(world.Store, "thread-1"), unfinished => unfinished.Record.OperationId == DurablePlan.Operation);
    }

    [Fact(Timeout = 120_000)]
    public async Task ALongRepeatDelay_IsWaitedOutByTheDurablePlan_AcrossARestart_WithoutCountingAgainstTheDeadline()
    {
        // A delay of 30 seconds or more is journaled and the execution suspends (6.5c); a durable plan waits it out and carries on from the
        // journal, with its clock stopped: the 31 s delay is longer than the plan's 20 s timeout. The process stops in the delay.
        var world = new DurablePlan();
        using var crash = new CancellationTokenSource();
        Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> polls = (call, _) => Task.FromResult(FakePlanScope.Ok(
            call, world.Count("GetBuildStatusSafe:b") >= 2 ? """{"status":"Succeeded","url":"u"}""" : """{"status":"Running","url":"u"}"""));
        var first = world.StartAsync(
            """{"id":"poll","call":"GetBuildStatusSafe","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":3,"delay":"31s"},"show":["status"]}""",
            world.Answer(answer: polls), ",\"timeout\":\"20s\"", crash.Token);
        var started = DateTimeOffset.UtcNow;
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.False(first.IsCompleted);
        await crash.CancelAsync();
        await DurablePlan.Within(first);
        Assert.Equal(1, world.Count("GetBuildStatusSafe:b"));

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(answer: polls)), seconds: 100)).ToJson();

        Assert.True(PlanRun.Status(result, "poll") == "succeeded", result.GetRawText());
        Assert.Equal("until_held", PlanRun.Reason(result, "poll"));
        Assert.Equal(2, world.Count("GetBuildStatusSafe:b"));
        Assert.Equal(2, PlanRun.Step(result, "poll").GetProperty("iterations").GetProperty("count").GetInt32());
        // The delay was waited out (it ran from the first life's journal), not skipped.
        Assert.True(DateTimeOffset.UtcNow - started >= TimeSpan.FromSeconds(30));
    }
}
