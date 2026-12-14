using System.Diagnostics;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// 048 9.10 / 6.7c: a resumed plan gets the active running time it had left. Process downtime and approval waits are not active time;
/// the time used is recorded at every step settle, ready-set end and approval wait start, and accumulates across restarts, so a plan
/// cannot be stretched past its deadline by stopping it. The margins are wide: these are real clocks.
/// </summary>
public sealed class ToolGraphResumeDeadlineTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(1200);

    private static string Chain(int steps) => string.Join(",", Enumerable.Range(1, steps).Select(index =>
        index == 1
            ? "{\"id\":\"s1\",\"call\":\"GetBuildStatusSafe\",\"args\":{\"buildId\":\"s1\"}}"
            : $"{{\"id\":\"s{index}\",\"call\":\"GetBuildStatusSafe\",\"args\":{{\"buildId\":\"s{index}\"}},\"after\":[\"s{index - 1}\"]}}"));

    // Every call takes `Step`; a call named in `stopAt` is where the life ends (the test stops it there, once it is in).
    private static Func<FunctionCallContent, CancellationToken, Task> Slow(string? stopAt, DurablePlan.Hold hold) => async (call, token) =>
    {
        if (PlanRun.Text(call, "buildId") == stopAt)
            await hold.Wait(token);
        await Task.Delay(Step, token);
    };

    private static async Task<TimeSpan> ActiveOf(DurablePlan world) =>
        (await ToolGraphPlanLedger.OpenAsync(world.Store, DurablePlan.Operation))!.Active;

    [Fact(Timeout = 120_000)]
    public async Task AResumeAfterSomeActiveTime_HasTheRestOfTheTime_NotAFreshDeadline()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        // 5 s of active time; two steps of 1.2 s are done when the process stops in the third.
        var first = world.StartAsync(Chain(5), world.Answer(Slow("s3", hold)), ",\"timeout\":\"5s\"", crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);
        var used = await ActiveOf(world);
        Assert.InRange(used, TimeSpan.FromMilliseconds(2200), TimeSpan.FromMilliseconds(3600));

        var clock = Stopwatch.StartNew();
        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(Slow(null, hold))))).ToJson();
        clock.Stop();

        // About 2.6 s were left: s3 and s4 run (2.4 s), s5 is cut off, well before the 6 s a fresh 5 s deadline plus its steps would take.
        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        Assert.Equal("succeeded", PlanRun.Status(result, "s2"));
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(3800));
        Assert.NotEqual("succeeded", PlanRun.Status(result, "s5"));
    }

    [Fact(Timeout = 120_000)]
    public async Task DowntimeDoesNotCount_AResumeAfterALongOutageDoesNotTimeOutAtOnce()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(Chain(3), world.Answer(Slow("s2", hold)), ",\"timeout\":\"4s\"", crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        // The outage is longer than the whole deadline.
        await Task.Delay(TimeSpan.FromSeconds(4.5));
        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(Slow(null, hold))))).ToJson();

        Assert.False(result.TryGetProperty("reason", out var reason) && reason.GetString() == "timeout", result.GetRawText());
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("succeeded", PlanRun.Status(result, "s3"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AnApprovalWaitIsNotActiveTime_ItIsRecordedWhenTheWaitStarts_AndARestartInTheWaitKeepsTheTimeLeft()
    {
        var world = new DurablePlan();
        var hold = new DurablePlan.Hold();
        using var crash = new CancellationTokenSource();
        var first = world.StartAsync(
            Chain(2), world.Answer(async (call, token) =>
            {
                await Task.Delay(Step, token);
                if (PlanRun.Text(call, "buildId") == "s2")
                {
                    // The second step waits for an approval; the process stops in the wait.
                    await using (await world.LastScope!.Waits.EnterAsync("plan-1"))
                        await hold.Wait(token);
                }
            }), ",\"timeout\":\"3s\"", crash.Token);
        await DurablePlan.Held(hold, first);
        // The wait has gone on longer than the plan's whole timeout would allow a running plan.
        await Task.Delay(TimeSpan.FromSeconds(3.2));
        await crash.CancelAsync();
        await DurablePlan.Within(first);
        var used = await ActiveOf(world);
        // Only the running time before the wait: s1 (1.2 s) and s2's own 1.2 s that came first.
        Assert.InRange(used, TimeSpan.FromMilliseconds(2000), TimeSpan.FromMilliseconds(3000));
        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(async (_, token) => await Task.Delay(TimeSpan.FromMilliseconds(100), token))))).ToJson();

        Assert.False(result.TryGetProperty("reason", out var reason) && reason.GetString() == "timeout", result.GetRawText());
        Assert.Equal("completed", result.GetProperty("status").GetString());
    }

    [Fact(Timeout = 120_000)]
    public async Task RepeatedRestarts_DoNotStretchThePlanBeyondItsDeadline()
    {
        var world = new DurablePlan();
        using var crash = new CancellationTokenSource();
        var hold = new DurablePlan.Hold();
        // 4 s of active time, steps of 1.2 s: the plan is stopped in step 2, again in step 3, and runs out of time in step 4.
        var first = world.StartAsync(Chain(6), world.Answer(Slow("s2", hold)), ",\"timeout\":\"4s\"", crash.Token);
        await DurablePlan.Held(hold, first);
        await crash.CancelAsync();
        await DurablePlan.Within(first);

        using var crashAgain = new CancellationTokenSource();
        var holdAgain = new DurablePlan.Hold();
        var second = world.ResumeAsync(world.Answer(Slow("s3", holdAgain)), crashAgain.Token);
        await DurablePlan.Held(holdAgain, second);
        await crashAgain.CancelAsync();
        await DurablePlan.Within(second);
        var used = await ActiveOf(world);
        Assert.InRange(used, TimeSpan.FromMilliseconds(2200), TimeSpan.FromMilliseconds(3800));

        var clock = Stopwatch.StartNew();
        var result = (await DurablePlan.Within(world.ResumeAsync(world.Answer(Slow(null, hold))))).ToJson();
        clock.Stop();

        // The three lives together did not get more than the deadline (plus the granularity of the checkpoints): the last has what was left.
        Assert.Equal("timeout", result.GetProperty("reason").GetString());
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(3000));
        Assert.NotEqual("succeeded", PlanRun.Status(result, "s6"));
    }
}
