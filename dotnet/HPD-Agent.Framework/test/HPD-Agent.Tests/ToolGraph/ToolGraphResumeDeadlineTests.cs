using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// 048 9.10 / 6.7c: a resumed plan gets the active running time it had left. Process downtime and approval waits are not active time;
/// the time used is recorded at every step settle, ready-set end and approval wait start, and accumulates across restarts, so a plan
/// cannot be stretched past its deadline by stopping it. The calls move the plan's clock, so the times are exact.
/// </summary>
public sealed class ToolGraphResumeDeadlineTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(1200);

    private static string Chain(int steps) => string.Join(",", Enumerable.Range(1, steps).Select(index =>
        index == 1
            ? "{\"id\":\"s1\",\"call\":\"GetBuildStatusSafe\",\"args\":{\"buildId\":\"s1\"}}"
            : $"{{\"id\":\"s{index}\",\"call\":\"GetBuildStatusSafe\",\"args\":{{\"buildId\":\"s{index}\"}},\"after\":[\"s{index - 1}\"]}}"));

    // Every call takes `Step`; a call named in `stopAt` is where the life ends (the test stops it there, once it is in).
    private static Func<FunctionCallContent, CancellationToken, Task> Slow(PlanClock clock, string? stopAt, DurablePlan.Hold hold) => async (call, token) =>
    {
        if (PlanRun.Text(call, "buildId") == stopAt)
            await hold.Wait(token);
        clock.Spend(Step, token);
    };

    private static async Task<TimeSpan> ActiveOf(DurablePlan world) =>
        (await ToolGraphPlanLedger.OpenAsync(world.Store, DurablePlan.Operation))!.Active;

    [Fact(Timeout = 120_000)]
    public async Task AResumeAfterSomeActiveTime_HasTheRestOfTheTime_NotAFreshDeadline()
    {
        var clock = new PlanClock();
        var world = new DurablePlan { Time = clock };
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        // 5 s of active time; two steps of 1.2 s are done when the process stops in the third.
        var first = world.StartAsync(Chain(5), world.Answer(Slow(clock, "s3", hold)), ",\"timeout\":\"5s\"", crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);
        var used = await ActiveOf(world);
        Assert.Equal(2 * Step, used);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(Slow(clock, null, hold))))).ToJson();

        // 2.6 s were left: s3 and s4 run (2.4 s) and s5 is cut off; with a fresh 5 s deadline it would have ended.
        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        Assert.Equal("succeeded", PlanRun.Status(result, "s2"));
        Assert.Equal("succeeded", PlanRun.Status(result, "s4"));
        Assert.Equal(TimeSpan.FromSeconds(5), await ActiveOf(world));
        Assert.NotEqual("succeeded", PlanRun.Status(result, "s5"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AStepThatEndsAfterItsRunStopped_WritesNothing_AndThePlanGoesOnWithTheTimeItHadLeft()
    {
        var clock = new PlanClock();
        var world = new DurablePlan { Time = clock };
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(Chain(5), world.Answer(Slow(clock, "s3", hold)), ",\"timeout\":\"5s\"", crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        // What such a step does: it records its time, or a call records that its body starts, which then does not run.
        await Assert.ThrowsAsync<OperationCanceledException>(() => world.LastLedger!.CheckpointAsync(static () => TimeSpan.Zero));
        await Assert.ThrowsAsync<OperationCanceledException>(() => world.LastLedger!.EffectStartedAsync("late"));

        Assert.Equal(2 * Step, await ActiveOf(world));
        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(Slow(clock, null, hold))))).ToJson();
        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        Assert.Equal(TimeSpan.FromSeconds(5), await ActiveOf(world));
    }

    [Fact]
    public void TheTimeUsed_StaysAsItWasWhenTheDeadlineIsDisposed()
    {
        var clock = new PlanClock();
        var deadline = new ToolGraphDeadline(TimeSpan.FromSeconds(5), CancellationToken.None, TimeSpan.FromSeconds(1), clock);
        clock.Advance(Step);
        deadline.Dispose();
        clock.Advance(Step);
        deadline.Dispose();
        Assert.Equal(TimeSpan.FromSeconds(1) + Step, deadline.Active);
    }

    [Fact(Timeout = 120_000)]
    public async Task DowntimeDoesNotCount_AResumeAfterALongOutageDoesNotTimeOutAtOnce()
    {
        var clock = new PlanClock();
        var world = new DurablePlan { Time = clock };
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(Chain(3), world.Answer(Slow(clock, "s2", hold)), ",\"timeout\":\"4s\"", crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        // The outage is longer than the whole deadline.
        clock.Advance(TimeSpan.FromSeconds(4.5));
        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(Slow(clock, null, hold))))).ToJson();

        Assert.False(result.TryGetProperty("reason", out var reason) && reason.GetString() == "timeout", result.GetRawText());
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("succeeded", PlanRun.Status(result, "s3"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AnApprovalWaitIsNotActiveTime_ItIsRecordedWhenTheWaitStarts_AndARestartInTheWaitKeepsTheTimeLeft()
    {
        var clock = new PlanClock();
        var world = new DurablePlan { Time = clock };
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(
            Chain(2), world.Answer(async (call, token) =>
            {
                clock.Spend(Step, token);
                if (PlanRun.Text(call, "buildId") == "s2")
                {
                    // The second step waits for an approval; the process stops in the wait.
                    await using (await world.LastScope!.Waits.EnterAsync("plan-1"))
                        await hold.Wait(token);
                }
            }), ",\"timeout\":\"3s\"", crash.Token);
        await DurablePlan.Held(hold, first);
        // The wait has gone on longer than the plan's whole timeout would allow a running plan.
        clock.Advance(TimeSpan.FromSeconds(3.2));
        await crash.CancelAsync();
        await DurablePlan.Within(first);
        var used = await ActiveOf(world);
        // Only the running time before the wait: s1 (1.2 s) and s2's own 1.2 s that came first.
        Assert.Equal(2 * Step, used);
        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer((_, token) => { clock.Spend(TimeSpan.FromMilliseconds(100), token); return Task.CompletedTask; })))).ToJson();

        Assert.False(result.TryGetProperty("reason", out var reason) && reason.GetString() == "timeout", result.GetRawText());
        Assert.Equal("completed", result.GetProperty("status").GetString());
    }

    [Fact(Timeout = 120_000)]
    public async Task RepeatedRestarts_DoNotStretchThePlanBeyondItsDeadline()
    {
        var clock = new PlanClock();
        var world = new DurablePlan { Time = clock };
        using var crash = new CancellationTokenSource();
        var hold = new DurablePlan.Hold();
        // 4 s of active time, steps of 1.2 s: the plan is stopped in step 2, again in step 3, and runs out of time in step 4.
        var first = world.StartAsync(Chain(6), world.Answer(Slow(clock, "s2", hold)), ",\"timeout\":\"4s\"", crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        using var crashAgain = new CancellationTokenSource();
        var holdAgain = new DurablePlan.Hold();
        var second = world.ResumeAsync(world.Answer(Slow(clock, "s3", holdAgain)), crashAgain.Token);
        await DurablePlan.Held(holdAgain, second);
        await crashAgain.CancelAsync();
        await DurablePlan.Within(second);
        var used = await ActiveOf(world);
        Assert.Equal(2 * Step, used);

        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(Slow(clock, null, hold))))).ToJson();

        // The three lives together got the deadline and no more: the last had 1.6 s left, enough for s3 and not for s4.
        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        Assert.Equal("succeeded", PlanRun.Status(result, "s3"));
        Assert.NotEqual("succeeded", PlanRun.Status(result, "s4"));
        Assert.Equal(TimeSpan.FromSeconds(4), await ActiveOf(world));
    }
}
