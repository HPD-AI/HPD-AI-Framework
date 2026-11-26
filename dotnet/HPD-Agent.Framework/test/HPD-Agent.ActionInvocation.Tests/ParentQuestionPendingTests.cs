using HPD.Agent;
using HPD.Agent.Serialization;

namespace HPD.Agent.ActionInvocation.Tests;

public sealed class ParentQuestionPendingTests
{
    [Fact]
    public async Task PendingQuestionsExcludeAnsweredAndOtherExecutionRequests()
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var child = new ThreadKey("session", "child");
        var controller = new ThreadKey("session", "parent");
        var first = new ParentQuestionRequestEvent(
            "first", "Parent", controller, [new("q1", "First?")])
        { ThreadExecutionId = "execution-1" };
        var second = new ParentQuestionRequestEvent(
            "second", "Parent", controller, [new("q2", "Second?")])
        { ThreadExecutionId = "execution-2" };
        await store.AppendThreadEventsAsync(child,
        [
            first,
            new QuestionResponseEvent("first", "Parent", QuestionOutcome.Answered, [])
            { ThreadExecutionId = "execution-1" },
            second
        ]);

        var executionOne = await ParentQuestions.PendingAsync(
            store, child, "execution-1", CancellationToken.None);
        var executionTwo = await ParentQuestions.PendingAsync(
            store, child, "execution-2", CancellationToken.None);

        Assert.Empty(executionOne);
        Assert.Equal("second", Assert.Single(executionTwo).RequestId);
    }
}
