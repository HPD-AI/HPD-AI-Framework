using HPD.Agent.Tests.Infrastructure;

namespace HPD.Agent.Tests.Session;

public sealed class SessionDeletionContentTests
{
    [Fact]
    public async Task DeletingASession_RemovesItsContent()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("deletion-test", new AgentConfig { Name = "deletion-test" }
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();
        var sessionId = await agent.CreateSessionAsync();
        var thread = new ThreadKey(sessionId, "main");
        await agent.Content.UploadAsync(thread, new MemoryStream([1, 2, 3]), "notes.txt", "text/plain");
        Assert.Single(await agent.Content.ListAsync(thread));

        await agent.DeleteSessionAsync(sessionId);

        Assert.Empty(await agent.Content.ListAsync(thread));
    }

    [Fact]
    public async Task DeletingAThread_RemovesOnlyItsContent()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("thread-deletion-test", new AgentConfig { Name = "thread-deletion-test" }
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();
        var sessionId = await agent.CreateSessionAsync();
        await agent.CreateThreadAsync(sessionId, "side");
        var main = new ThreadKey(sessionId, "main");
        var side = new ThreadKey(sessionId, "side");
        await agent.Content.UploadAsync(main, new MemoryStream([1]), "main.txt", "text/plain");
        await agent.Content.UploadAsync(side, new MemoryStream([2]), "side.txt", "text/plain");

        await agent.DeleteThreadAsync(sessionId, "side");

        Assert.Empty(await agent.Content.ListAsync(side));
        Assert.Single(await agent.Content.ListAsync(main));
    }
}
