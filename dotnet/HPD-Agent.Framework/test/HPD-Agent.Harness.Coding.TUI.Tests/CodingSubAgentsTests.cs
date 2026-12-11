using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.Harness.Coding.TUI.Tests;

public sealed class CodingSubAgentsTests
{
    [Fact]
    public void Invocation_UpdatesAndEndsOneRow()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("call-1", "SubAgents", "message-1"),
            new ToolCallArgsEvent("call-1", """{"action":"reviewer","input":"Read and analyze the Helium project."}"""),
            new SubAgentInvocationStartedEvent("invocation-1", "call-1", "reviewer-agent", "session-1", "child-1",
                "reviewer", SubAgentContextPolicy.Fresh, AgentInvocationMode.Synchronous));

        var running = coding.Payloads<CodingSubAgentRow>().Should().ContainSingle().Subject;
        running.State.Should().Be(CodingSubAgentState.Running);
        running.ContextPolicy.Should().Be(SubAgentContextPolicy.Fresh);
        running.Detail.Should().Be("Read and analyze the Helium project.");
        coding.Tool("call-1").IsClaimed.Should().BeTrue();

        coding.Apply(new SubAgentInvocationCompletedEvent("invocation-1", "Helium uses a layered mathematical architecture."));

        var completed = coding.Payloads<CodingSubAgentRow>().Should().ContainSingle().Subject;
        completed.State.Should().Be(CodingSubAgentState.Completed);
        completed.Detail.Should().Be("Helium uses a layered mathematical architecture.");
        var rendered = coding.Render();
        rendered.Should().Contain("• reviewer");
        rendered.Should().Contain("completed · fresh · synchronous");
        rendered.Should().Contain("Helium uses a layered mathematical architecture.");
    }

    [Fact]
    public void EndWithoutAStart_AddsAnEndedRow()
    {
        var coding = new CodingProjection();

        coding.Apply(new SubAgentInvocationFailedEvent("invocation-1", "InvalidOperationException", "No assistant response was produced."));

        var row = coding.Payloads<CodingSubAgentRow>().Should().ContainSingle().Subject;
        row.State.Should().Be(CodingSubAgentState.Failed);
        row.Detail.Should().Be("No assistant response was produced.");
        coding.Render().Should().Contain("■ subagent");
    }

    [Fact]
    public void LongPromptAndSummary_AreBounded()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("call-1", "SubAgents", "message-1"),
            new ToolCallArgsEvent("call-1", $$"""{"action":"worker","input":"{{new string('p', 400)}}"}"""));
        coding.Payloads<CodingSubAgentRow>().Single().Detail!.Length.Should().Be(160);

        coding.Apply(
            new SubAgentInvocationStartedEvent("invocation-1", "call-1", "worker-agent", "session-1", "child-1",
                "worker", SubAgentContextPolicy.Handoff, AgentInvocationMode.Background),
            new SubAgentInvocationCompletedEvent("invocation-1", new string('s', 500)));

        var completed = coding.Payloads<CodingSubAgentRow>().Should().ContainSingle().Subject;
        completed.Detail!.Length.Should().Be(240);
        completed.Mode.Should().Be(AgentInvocationMode.Background);
    }

    [Fact]
    public void ControlAction_UsesTheActionAndChildAsLabels()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("call-1", "SubAgents", "message-1"),
            new ToolCallArgsEvent("call-1", """{"request":{"action":"continue","child":"worker-1","input":"finish tests"}}"""));

        var row = coding.Payloads<CodingSubAgentRow>().Should().ContainSingle().Subject;
        row.RoleName.Should().Be("continue");
        row.TaskName.Should().Be("worker-1");
        row.Detail.Should().Be("finish tests");
        coding.Render().Should().Contain("• continue · worker-1");

        coding.Apply(new ToolCallResultEvent("call-1", new ToolResultPayload { Text = "completed" }, Name: "SubAgents")
        {
            Disposition = FunctionInvocationDisposition.Success
        });

        coding.Payloads<CodingSubAgentRow>().Single().State.Should().Be(CodingSubAgentState.Completed);
    }

    [Fact]
    public void FailedResult_WithoutAnInvocation_EndsAsFailed()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("call-1", "SubAgents", "message-1"),
            new ToolCallResultEvent("call-1", new ToolResultPayload { Text = "unknown child" }, Name: "SubAgents")
            {
                Disposition = FunctionInvocationDisposition.Failed
            });

        var row = coding.Payloads<CodingSubAgentRow>().Single();
        row.State.Should().Be(CodingSubAgentState.Failed);
        row.Detail.Should().Be("unknown child");
    }

    [Fact]
    public void NonObjectArgs_KeepTheRowPreparing()
    {
        var coding = new CodingProjection();
        coding.Apply(new ToolCallStartEvent("call-1", "SubAgents", "message-1"));

        var apply = () => coding.Apply(new ToolCallArgsEvent("call-1", "\"worker\""));

        apply.Should().NotThrow();
        coding.Payloads<CodingSubAgentRow>().Single().State.Should().Be(CodingSubAgentState.Preparing);
    }

    [Fact]
    public void RoleTools_AreDelegationsToo()
    {
        var coding = new CodingProjection();

        coding.Apply(new ToolCallStartEvent("call-1", "explore", "message-1"));

        coding.Payloads<CodingSubAgentRow>().Single().RoleName.Should().Be("explore");
        coding.Tool("call-1").IsClaimed.Should().BeTrue();
    }

    [Fact]
    public void SubagentWork_LandsInTheChildProjection()
    {
        var coding = new CodingProjection();
        var child = new ThreadKey("session-1", "child-1");
        var inChild = new ThreadEventContext { Thread = child, Depth = 1 };
        var events = new CommandEvents("child-cmd", "child-call");

        coding.Apply(
            new ToolCallStartEvent("call-1", "SubAgents", "message-1"),
            new SubAgentInvocationStartedEvent("invocation-1", "call-1", "worker-agent", "session-1", "child-1",
                "worker", SubAgentContextPolicy.Handoff, AgentInvocationMode.Synchronous));
        coding.Projection.Apply(new ToolCallStartEvent("child-call", "ExecuteCommand", "child-message"), inChild);
        coding.Projection.Apply(events.Started("dotnet test"), inChild);
        coding.Projection.Apply(events.Output("child output\n"), inChild);

        // The parent shows the delegation; the child's command row is the child's.
        coding.Rows().Select(static row => row.Payload).Should().ContainSingle().Which.Should().BeOfType<CodingSubAgentRow>();
        var childProjection = coding.Projection.Children.Should().ContainSingle().Subject;
        childProjection.Thread.Should().Be(child);
        var childRow = CodingProjection.RowsOf(childProjection).Should().ContainSingle().Subject;
        childRow.Payload.Should().BeOfType<CodingCommandRow>().Which.Output.Single().Text.Should().Be("child output");
        childRow.Depth.Should().Be(1);
        childRow.Thread.Should().Be(child);
        // State is the root's: one extension state for the thread and its subagents.
        coding.CommandState.Find("child-cmd").Should().NotBeNull();
    }

    [Fact]
    public void Replay_KeepsTheOutcome()
    {
        var coding = new CodingProjection();
        AgentEvent[] events =
        [
            new ToolCallStartEvent("call-1", "SubAgents", "message-1"),
            new ToolCallArgsEvent("call-1", """{"action":"worker","input":"do it"}"""),
            new SubAgentInvocationStartedEvent("invocation-1", "call-1", "worker-agent", "session-1", "child-1",
                "worker", SubAgentContextPolicy.Handoff, AgentInvocationMode.Synchronous),
            new SubAgentInvocationCompletedEvent("invocation-1", "done")
        ];

        coding.Apply(events).Replay(events);

        var row = coding.Payloads<CodingSubAgentRow>().Should().ContainSingle().Subject;
        row.State.Should().Be(CodingSubAgentState.Completed);
        row.Detail.Should().Be("done");
    }
}
