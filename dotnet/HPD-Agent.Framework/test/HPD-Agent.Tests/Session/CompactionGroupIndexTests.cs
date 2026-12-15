using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Session;

public sealed class CompactionGroupIndexTests
{
    private static ChatMessage User(string id, string? turn = null) => Msg(ChatRole.User, id, turn, new TextContent(id));
    private static ChatMessage Text(string id, string? turn = null) => Msg(ChatRole.Assistant, id, turn, new TextContent(id));
    private static ChatMessage Reasoning(string id) => Msg(ChatRole.Assistant, id, null, new TextReasoningContent("thinking"));
    private static ChatMessage Call(string id, params string[] callIds) =>
        Msg(ChatRole.Assistant, id, null, callIds.Select(c => (AIContent)new FunctionCallContent(c, "Tool", new Dictionary<string, object?>())).ToArray());
    private static ChatMessage Result(string id, params string[] callIds) =>
        Msg(ChatRole.Tool, id, null, callIds.Select(c => (AIContent)new FunctionResultContent(c, "ok")).ToArray());

    private static ChatMessage Msg(ChatRole role, string id, string? turn, params AIContent[] contents)
    {
        var message = new ChatMessage(role, contents) { MessageId = id };
        if (turn is not null)
            message.AdditionalProperties = new() { ["hpd.messageTurnId"] = turn };
        return message;
    }

    private static string[] Ids(CompactionGroup group) => group.Messages.Select(static m => m.MessageId!).ToArray();

    [Fact]
    public void Kinds_AreAssignedPerMessage_AndSystemIsUngrouped()
    {
        var index = CompactionGroupIndex.Build([
            new ChatMessage(ChatRole.System, "sys") { MessageId = "sys" },
            User("u1"), Text("a1"),
            new ChatMessage(ChatRole.Assistant, "handoff") { MessageId = "sum", AdditionalProperties = new() { [CompactionEvidence.PriorSummaryKey] = true } }]);

        index.Groups.Select(static g => g.Kind).Should().Equal(
            CompactionGroupKind.User, CompactionGroupKind.AssistantText, CompactionGroupKind.Summary);
        index.Groups.SelectMany(Ids).Should().NotContain("sys");
    }

    [Fact]
    public void ToolCall_OwnsItsResultsAndLeadingReasoning()
    {
        var index = CompactionGroupIndex.Build([
            User("u"), Reasoning("r"), Call("c", "k1"), Result("res", "k1"), Text("done")]);

        index.Groups.Should().HaveCount(3);
        Ids(index.Groups[1]).Should().Equal("r", "c", "res");
        index.Groups[1].Kind.Should().Be(CompactionGroupKind.ToolCall);
        index.Groups[1].Selectable.Should().BeTrue();
    }

    [Fact]
    public void ParallelCalls_ShareOneGroupWithResultsInAnyOrder()
    {
        var index = CompactionGroupIndex.Build([
            User("u"), Call("c", "k1", "k2"), Result("r2", "k2"), Result("r1", "k1")]);

        index.Groups.Should().HaveCount(2);
        Ids(index.Groups[1]).Should().Equal("c", "r2", "r1");
        index.Groups[1].Selectable.Should().BeTrue();
    }

    [Fact]
    public void ResultsMatchByCallId_NotAdjacency()
    {
        var index = CompactionGroupIndex.Build([
            User("u"), Call("c1", "k1"), Call("c2", "k2"), Result("r1", "k1"), Result("r2", "k2")]);

        index.Groups.Should().HaveCount(3);
        Ids(index.Groups[1]).Should().Equal("c1", "r1");
        Ids(index.Groups[2]).Should().Equal("c2", "r2");
    }

    [Fact]
    public void ReasoningBetweenCallAndResult_JoinsTheGroup()
    {
        var index = CompactionGroupIndex.Build([
            User("u"), Call("c", "k1"), Reasoning("mid"), Result("res", "k1")]);

        index.Groups.Should().HaveCount(2);
        Ids(index.Groups[1]).Should().Equal("c", "mid", "res");
    }

    [Fact]
    public void ReasoningBeforeTheNextCall_BelongsToTheNextCall()
    {
        var index = CompactionGroupIndex.Build([
            User("u"), Call("c1", "k1"), Result("r1", "k1"), Reasoning("r"), Call("c2", "k2"), Result("r2", "k2")]);

        Ids(index.Groups[1]).Should().Equal("c1", "r1");
        Ids(index.Groups[2]).Should().Equal("r", "c2", "r2");
    }

    [Fact]
    public void ReasoningNotFollowedByACall_IsItsOwnAssistantGroup()
    {
        var index = CompactionGroupIndex.Build([User("u"), Reasoning("r"), Text("a")]);

        index.Groups.Select(static g => g.Kind).Should().Equal(
            CompactionGroupKind.User, CompactionGroupKind.AssistantText, CompactionGroupKind.AssistantText);
        Ids(index.Groups[1]).Should().Equal("r");
    }

    [Fact]
    public void OrphanResult_IsSelectableAndAttachesToNoCall()
    {
        var index = CompactionGroupIndex.Build([User("u"), Result("orphan", "missing"), Text("a")]);

        index.Groups.Should().HaveCount(3);
        index.Groups[1].Orphan.Should().BeTrue();
        index.Groups[1].Selectable.Should().BeTrue();
    }

    [Fact]
    public void InFlightCall_MakesItsGroupUnselectable()
    {
        var index = CompactionGroupIndex.Build([User("u"), Call("c", "k1", "k2"), Result("r", "k1")]);

        index.Groups[1].Selectable.Should().BeFalse("k2 has no result yet");
        index.Groups[0].Selectable.Should().BeTrue();
    }

    [Fact]
    public void ResultAnsweringTwoGroups_BindsThemTogether()
    {
        var index = CompactionGroupIndex.Build([
            User("u"), Call("c1", "k1"), Call("c2", "k2"), Result("both", "k1", "k2")]);

        index.Groups.Should().HaveCount(2);
        Ids(index.Groups[1]).Should().Equal("c1", "c2", "both");
        index.Groups[1].Selectable.Should().BeTrue();
    }

    [Fact]
    public void Turns_RunFromOneUserGroupToTheNext_UsingTheUserTurnId()
    {
        var index = CompactionGroupIndex.Build([
            User("u1", "t1"), Call("c", "k"), Result("r", "k"), Text("a1"), User("u2", "t2"), Text("a2")]);

        index.Turns.Select(static t => t.Key).Should().Equal("t1", "t2");
        index.Turns[0].Groups.Should().HaveCount(3);
        index.Turns[1].Groups.Should().HaveCount(2);
    }

    [Fact]
    public void MissingTurnIds_DeriveTurnsFromUserBoundaries()
    {
        var index = CompactionGroupIndex.Build([User("u1"), Text("a1"), User("u2"), Text("a2"), Text("a3")]);

        index.Turns.Should().HaveCount(2);
        index.Turns[0].Groups.Should().HaveCount(2);
        index.Turns[1].Groups.Should().HaveCount(3);
        index.Turns.Select(static t => t.Key).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public void LeadingSummaryAndCarriedUsers_FormANonUserLeadingTurn()
    {
        var carried = User("carried");
        carried.AdditionalProperties = new() { [ThreadCompactionEngine.CarriedUserMessageKey] = true };
        var index = CompactionGroupIndex.Build([
            new ChatMessage(ChatRole.Assistant, "h") { MessageId = "sum", AdditionalProperties = new() { [CompactionEvidence.PriorSummaryKey] = true } },
            carried, User("u1"), Text("a1")]);

        index.Turns.Should().HaveCount(2);
        index.Turns[0].HasUser.Should().BeFalse();
        index.Turns[0].Groups.Should().HaveCount(2);
        index.Turns[1].HasUser.Should().BeTrue();
    }
}
