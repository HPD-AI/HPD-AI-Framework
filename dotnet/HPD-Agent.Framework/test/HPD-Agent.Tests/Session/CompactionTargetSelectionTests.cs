using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Session;

/// <summary>038 'Selection and target': automatic compaction reduces the request to the target, oldest groups first.</summary>
public sealed class CompactionTargetSelectionTests
{
    private static ChatMessage Text(ChatRole role, string id, int tokens, string turn) =>
        new(role, new string('x', tokens * ChatRequestTokenEstimator.BytesPerToken))
        {
            MessageId = id,
            AdditionalProperties = new() { ["hpd.messageTurnId"] = turn }
        };

    private static long Size(IEnumerable<ChatMessage> messages) => messages.Sum(ChatRequestTokenEstimator.EstimateMessage);

    private static CompactionSpecification Removal(CompactionPreservation? preservation = null) => new()
    {
        Point = new CompactAtCurrentHead(),
        Preservation = preservation ?? new PreserveNoPreviousHistory(),
        Strategy = new RemovalCompaction()
    };

    /// <summary>Ten user/assistant pairs of about 500 tokens a message.</summary>
    private static Thread Conversation(int pairs = 10)
    {
        var thread = new Thread("s", "t");
        for (var i = 0; i < pairs; i++)
        {
            thread.Messages.Add(Text(ChatRole.User, $"u{i}", 500, $"turn-{i}"));
            thread.Messages.Add(Text(ChatRole.Assistant, $"a{i}", 500, $"turn-{i}"));
        }
        return thread;
    }

    private static async Task<ThreadCompactionExecutionResult> RunAsync(
        Thread thread, CompactionSpecification specification, long? target, long? usable = null)
    {
        var context = new ThreadCompactionContext(thread, thread.Messages, null, null)
        {
            Automatic = new CompactionAutomaticPlan { TargetTokens = target, UsableBudgetTokens = usable }
        };
        return await new ThreadCompactionEngine().ExecuteAsync(
            context, specification, "agent", 0, CompactionOrigin.Automatic, CompactionContinuation.Continue);
    }

    [Fact]
    public async Task Target_SelectsOldestGroupsOnlyUntilTheProjectedSizeReachesIt()
    {
        var thread = Conversation();
        var total = Size(thread.Messages);
        var originalIds = thread.Messages.Select(static m => m.MessageId).ToList();
        var originals = thread.Messages.ToList();

        var result = await RunAsync(thread, Removal(), target: 6_000);

        var prepared = result.Compaction!;
        // Oldest first, contiguous from the start.
        prepared.CompactedMessageIds.Should().Equal(originalIds.Take(prepared.CompactedMessageIds.Count));
        var remaining = prepared.ResultingMessages;
        Size(remaining).Should().BeLessThanOrEqualTo(6_000);
        // One group fewer would have been above the target: selection stops as soon as it fits.
        var oneMoreKept = Size(remaining) + ChatRequestTokenEstimator.EstimateMessage(
            originals[prepared.CompactedMessageIds.Count - 1]);
        oneMoreKept.Should().BeGreaterThan(6_000);
        total.Should().BeGreaterThan(6_000);
        prepared.CompactedMessageIds.Count.Should().BeLessThan(thread.Messages.Count);
    }

    [Fact]
    public async Task NoTarget_KeepsTodaysBehavior_AndCompactsEverythingOutsideTheTail()
    {
        var thread = Conversation();

        var result = await RunAsync(thread, Removal(new PreservePreviousTurns(2)), target: null);

        result.Compaction!.CompactedMessageIds.Should().HaveCount(16);
        result.Compaction.PreservedMessageIds.Should().Equal("u8", "a8", "u9", "a9");
    }

    [Fact]
    public async Task TargetBelowWhatPreservationAllows_CompactsEverythingEligibleAndNoMore()
    {
        var thread = Conversation();

        var result = await RunAsync(thread, Removal(new PreservePreviousTurns(2)), target: 100);

        result.Compaction!.CompactedMessageIds.Should().HaveCount(16);
        result.Compaction.ResultingMessages.Select(static m => m.MessageId).Should().Equal("u8", "a8", "u9", "a9");
    }

    [Fact]
    public async Task TargetAlreadyReachedByOlderTurns_LeavesTheInProgressTurnWhole()
    {
        var thread = Conversation(4);
        thread.Messages.Add(Text(ChatRole.User, "go", 100, "turn-run"));
        for (var i = 0; i < 12; i++)
        {
            thread.Messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"c{i}", "Tool", new Dictionary<string, object?>())])
            { MessageId = $"c-msg-{i}", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-run" } });
            thread.Messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", "r")])
            { MessageId = $"r-msg-{i}", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-run" } });
        }
        var turnSize = Size(thread.Messages.Skip(8));

        // Compacting the four earlier turns alone gets under the target, so the 12 tool groups are not eligible.
        var result = await RunAsync(thread, Removal(new PreservePreviousTurns(1)), target: turnSize + 1_500);

        var prepared = result.Compaction!;
        prepared.CompactedMessageIds.Should().OnlyContain(id => id.StartsWith('u') || id.StartsWith('a'));
        prepared.CompactedMessageIds.Should().NotContain(id => id.StartsWith("c-msg") || id.StartsWith("r-msg"));
        prepared.PreservedMessageIds.Should().Contain("c-msg-0").And.Contain("go");
    }

    [Fact]
    public async Task ProtectedTurnThatDoesNotFitTheTarget_BecomesEligibleExceptItsUserAndNewestToolGroups()
    {
        var thread = new Thread("s", "t");
        thread.Messages.Add(Text(ChatRole.User, "go", 100, "turn-run"));
        for (var i = 0; i < 20; i++)
        {
            thread.Messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"c{i}", "Tool", new Dictionary<string, object?>())])
            { MessageId = $"c-msg-{i}", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-run" } });
            thread.Messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", new string('r', 2_000))])
            { MessageId = $"r-msg-{i}", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-run" } });
        }
        var total = Size(thread.Messages);

        var result = await RunAsync(thread, Removal(new PreservePreviousTurns(1)), target: total / 2);

        var prepared = result.Compaction!;
        prepared.CompactedMessageIds.Should().NotContain("go");
        prepared.CompactedMessageIds.Should().StartWith("c-msg-0", "r-msg-0");
        Size(prepared.ResultingMessages).Should().BeLessThanOrEqualTo(total / 2);
        // The newest groups are never compacted.
        prepared.PreservedMessageIds.Should().Contain(["c-msg-19", "r-msg-19", "c-msg-16", "r-msg-16"]);
    }

    [Fact]
    public async Task CarriedUserCopies_CountAgainstTheProjectedSize()
    {
        var thread = Conversation();
        var specification = Removal(new PreservePreviousUserMessages(new PreviousItemCountLimit(2)));

        var result = await RunAsync(thread, specification, target: 3_000);

        var remaining = result.Compaction!.ResultingMessages;
        remaining.Count(static m => m.AdditionalProperties?.ContainsKey(ThreadCompactionEngine.CarriedUserMessageKey) == true)
            .Should().Be(2);
        Size(remaining).Should().BeLessThanOrEqualTo(3_000);
    }
}
