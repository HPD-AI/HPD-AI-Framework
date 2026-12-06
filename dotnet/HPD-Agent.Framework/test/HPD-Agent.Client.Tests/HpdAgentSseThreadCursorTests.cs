using System.Buffers.Text;
using System.Text;
using System.Text.Json;

namespace HPD.Agent.Client.Tests;

/// <summary>A stream of several threads writes each committed event's id as a token holding a position per thread.</summary>
public sealed class HpdAgentSseThreadCursorTests
{
    private static string Token(params (string Thread, long Sequence)[] positions) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(
            "[" + string.Join(",", positions.Select(position => $"[\"session\",\"{position.Thread}\",{position.Sequence}]")) + "]"));

    private static HpdAgentSseMessage Committed(string thread, string id) =>
        new("agent-event", id, JsonDocument.Parse(
            $$$"""{"event":{"type":"EVENT_A"},"route":{"origin":{"sessionId":"session","threadId":"{{{thread}}}"},"path":[],"threadExecutionId":null}}""")
            .RootElement.Clone());

    [Fact]
    public void SseState_ComparesEachThreadWithItsOwnPosition()
    {
        var state = new HpdAgentSseState(new HpdAgentSseAppliedCursor(4));

        // The plain number is the observed thread's position.
        Assert.Equal(HpdAgentSseDecision.Duplicate, state.Apply(Committed("main", "4"), 4));
        Assert.Equal(HpdAgentSseDecision.Committed, state.Apply(Committed("main", "5"), 5));
        // A child's first events have small sequence numbers of their own.
        var childFirst = Token(("main", 5), ("child", 1));
        Assert.Equal(HpdAgentSseDecision.Committed, state.Apply(Committed("child", childFirst), 1));
        Assert.Equal(HpdAgentSseDecision.Duplicate, state.Apply(Committed("child", childFirst), 1));
        Assert.Equal(HpdAgentSseDecision.Committed, state.Apply(Committed("main", Token(("main", 6), ("child", 1))), 6));
        Assert.Equal(Token(("main", 6), ("child", 1)), state.AppliedCursor.ToString());

        // A stored token resumes every thread.
        var resumed = new HpdAgentSseState(state.AppliedCursor);
        Assert.Equal(HpdAgentSseDecision.Duplicate, resumed.Apply(Committed("child", childFirst), 1));
        Assert.Equal(HpdAgentSseDecision.Committed, resumed.Apply(Committed("child", Token(("main", 6), ("child", 2))), 2));
    }

    [Fact]
    public void SseState_RejectsATokenThatDoesNotMatchTheEvent()
    {
        var state = new HpdAgentSseState();

        var error = Assert.Throws<HpdAgentStreamException>(() =>
            state.Apply(Committed("child", Token(("main", 3), ("child", 2))), 3));

        Assert.Contains("did not match", error.Message, StringComparison.Ordinal);
        Assert.False(HpdAgentSseAppliedCursor.TryParse("not a cursor", out _));
    }
}
