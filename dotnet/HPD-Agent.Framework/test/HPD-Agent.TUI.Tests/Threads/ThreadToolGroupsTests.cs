using HPD.Agent.TUI.Threads;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>Ported from typescript/hpd-agent-headless-ui/__tests__/tool-groups.test.ts.</summary>
public sealed class ThreadToolGroupsTests
{
    private static readonly ThreadWorkPart Reasoning = new ThreadReasoningPart("reasoning:m", "m");

    private static ThreadWorkPart Tool(string callId, string name, ToolCallStatus status = ToolCallStatus.Completed)
        => new ThreadToolPart("tool:" + callId, new ToolCall(callId, name, "m") { Status = status, TurnId = "t" });

    private static ThreadWorkPart Draft(string id, string text)
    {
        var message = new ThreadMessage(id, "assistant") { Placement = MessagePlacement.Work };
        message.SetText(text);
        return new ThreadAssistantDraftPart("draft:" + id, message);
    }

    [Fact]
    public void ConsecutiveCalls_FoldIntoOneGroup()
    {
        var parts = ThreadToolGroups.Group([Tool("a", "multiply"), Tool("b", "add"), Tool("c", "multiply")]);

        var part = Assert.IsType<ThreadToolGroupPart>(Assert.Single(parts));
        Assert.Equal("tool-group:a", part.Id);
        Assert.Equal("Used 3 tools", part.Group.Label);
        Assert.Equal("multiply ×2, add", part.Group.Summary);
        Assert.Equal(["a", "b", "c"], part.Group.Tools.Select(call => call.CallId));
        Assert.False(part.Group.OpenByDefault);
    }

    [Fact]
    public void LoneCall_StaysACall()
    {
        var parts = ThreadToolGroups.Group([Tool("a", "add"), Reasoning, Tool("b", "add")]);

        Assert.Equal([ThreadWorkPartKind.Tool, ThreadWorkPartKind.Reasoning, ThreadWorkPartKind.Tool], parts.Select(part => part.Kind));
    }

    [Fact]
    public void Runs_SplitAtOtherParts_AndKeepTheirOrder()
    {
        var parts = ThreadToolGroups.Group([Tool("a", "add"), Tool("b", "add"), Reasoning, Tool("c", "divide"), Tool("d", "power")]);

        Assert.Equal(["tool-group:a", "reasoning:m", "tool-group:c"], parts.Select(part => part.Id));
    }

    [Fact]
    public void GroupId_StaysWhileTheRunGrows()
    {
        var first = ThreadToolGroups.Group([Tool("a", "add"), Tool("b", "add")]);
        var later = ThreadToolGroups.Group([Tool("a", "add"), Tool("b", "add"), Tool("c", "add")]);

        Assert.Equal(first[0].Id, later[0].Id);
    }

    [Fact]
    public void Group_IsActiveWhileACallRuns_AndOpensOnAnError()
    {
        var active = Assert.IsType<ThreadToolGroupPart>(ThreadToolGroups.Group([Tool("a", "add"), Tool("b", "add", ToolCallStatus.Executing)])[0]).Group;
        var failed = Assert.IsType<ThreadToolGroupPart>(
            ThreadToolGroups.Group([Tool("a", "add", ToolCallStatus.Failed), Tool("b", "add", ToolCallStatus.Executing)])[0]).Group;

        Assert.Equal(ThreadToolGroupStatus.Active, active.Status);
        Assert.Equal("Using 2 tools", active.Label);
        Assert.False(active.OpenByDefault);
        Assert.Equal(ThreadToolGroupStatus.Failed, failed.Status);
        Assert.True(failed.OpenByDefault);
    }

    [Fact]
    public void EmptyDrafts_AreDropped_SoToolOnlyStepsJoinOneRun()
    {
        var parts = ThreadToolGroups.Group([Draft("1", ""), Tool("a", "multiply"), Tool("b", "multiply"), Draft("2", "  "),
            Tool("c", "add"), Draft("3", "Total: 16.85")]);

        Assert.Equal(["tool-group:a", "draft:3"], parts.Select(part => part.Id));
    }

    [Fact]
    public void MinimumOfOne_MakesALoneCallAGroup()
    {
        var part = Assert.IsType<ThreadToolGroupPart>(Assert.Single(ThreadToolGroups.Group([Tool("a", "add")], minSize: 1)));

        Assert.Equal("tool-group:a", part.Group.Id);
        Assert.Equal("Used 1 tool", part.Group.Label);
        Assert.Equal("add", part.Group.Summary);
    }

    [Fact]
    public void LargerMinimum_IsHonoured()
    {
        var parts = ThreadToolGroups.Group([Tool("a", "add"), Tool("b", "add")], minSize: 3);

        Assert.Equal([ThreadWorkPartKind.Tool, ThreadWorkPartKind.Tool], parts.Select(part => part.Kind));
    }
}
