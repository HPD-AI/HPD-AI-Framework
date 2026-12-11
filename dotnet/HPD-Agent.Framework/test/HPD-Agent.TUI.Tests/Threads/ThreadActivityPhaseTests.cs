using HPD.Agent.TUI.Threads;
using static HPD.Agent.TUI.Tests.Threads.Ev;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>Ported from typescript/hpd-agent-headless-ui/__tests__/thread-activity-phase.test.ts.</summary>
public sealed class ThreadActivityPhaseTests
{
    [Fact]
    public void Phase_FollowsATurn()
    {
        var projection = new ThreadProjection();
        Assert.Equal(ThreadActivityPhase.Idle, projection.Activity.Phase);

        projection.Project(TurnStarted("turn1"));
        Assert.Equal(ThreadActivityPhase.Thinking, projection.Activity.Phase);

        projection.Project(ToolStart("t1", "add").In("turn1"));
        Assert.Equal(ThreadActivityPhase.Tool, projection.Activity.Phase);

        projection.Project(ToolResult("t1", "3").In("turn1"));
        Assert.Equal(ThreadActivityPhase.Thinking, projection.Activity.Phase);

        projection.Project(Start("a2").In("turn1"));
        Assert.Equal(ThreadActivityPhase.Thinking, projection.Activity.Phase);

        projection.Project(Delta("a2", "The answer").In("turn1"));
        Assert.Equal(ThreadActivityPhase.Responding, projection.Activity.Phase);
    }

    [Fact]
    public void StoppedRun_SettlesARunningCallAsCancelled_AndIsNotBusy()
    {
        var projection = new ThreadProjection().Project(
            ExecutionStarted("x1", "a"),
            TurnStarted("turn1"),
            ToolStart("t1", "add").In("turn1"),
            ToolStart("t2", "add").In("turn1"),
            ToolResult("t1", "3").In("turn1"));
        Assert.Equal(ThreadActivityPhase.Tool, projection.Activity.Phase);

        projection.Project(ExecutionFinished("x1", ThreadExecutionOutcome.Cancelled, agent: "a"));

        var work = projection.WorkGroups[0];
        Assert.Equal(ThreadWorkStatus.Cancelled, work.Status);
        Assert.Equal([ToolCallStatus.Completed, ToolCallStatus.Cancelled], ThreadProjectionTests.Tools(work).Select(tool => tool.Status));
        Assert.Empty(projection.ActiveTools);
        Assert.Equal(ThreadActivityPhase.Idle, projection.Activity.Phase);
        Assert.False(projection.Activity.IsBusy);
        var group = Assert.IsType<ThreadToolGroupPart>(ThreadToolGroups.Group(work.Parts, minSize: 1)[0]).Group;
        Assert.Equal(ThreadToolGroupStatus.Cancelled, group.Status);
        Assert.Equal("Stopped · 2 tools", group.Label);
    }

    [Fact]
    public void StoppedRun_IsNotAnError()
    {
        var projection = new ThreadProjection().Project(
            ExecutionStarted("x1", "a"),
            TurnStarted("turn1"),
            ToolStart("t1", "add").In("turn1"),
            (TurnError("turn1", "The operation was canceled.") with
            {
                Cancellation = new AgentInputCancellation(AgentInputCancellationCause.Explicit, "user", "client")
            }).In("turn1"),
            ExecutionFinished("x1", ThreadExecutionOutcome.Cancelled, agent: "a"));

        Assert.Null(projection.Error);
        Assert.Equal(ThreadWorkStatus.Cancelled, projection.WorkGroups[0].Status);
    }

    [Fact]
    public void RealFailure_IsStillReported()
    {
        var projection = new ThreadProjection().Project(TurnStarted("turn1"), TurnError("turn1", "The model refused.").In("turn1"));

        Assert.Equal("The model refused.", projection.Error);
        Assert.Equal(ThreadWorkStatus.Failed, projection.WorkGroups[0].Status);
    }
}
