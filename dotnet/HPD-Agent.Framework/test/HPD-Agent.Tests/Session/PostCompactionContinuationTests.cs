using Microsoft.Extensions.AI;
using Xunit;
using System.Runtime.CompilerServices;

namespace HPD.Agent.Tests.Session;

/// <summary>Exercises the public run/compact/run path across durable thread loading.</summary>
public sealed class PostCompactionContinuationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextRunReceivesSummaryAfterCompaction(bool recreateAgent)
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var client = new CaptureClient();
        async Task<AgentRuntime> Build(string name = "continuation-test") => await new AgentRuntimeBuilder()
            .WithSessionStore(store)
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(name, new AgentConfig
        {
            Name = name, Compaction = new CompactionSettings(),
            Clients = new AgentClientsConfig { Chat = new ChatClientConfig() }
        }
                .WithChatClient(client))
            .BuildAsync();
        var agent = await Build();
        var first = (await agent.CreateSessionAsync("continuation-session")).Key;
        await agent.RunAsync("Remember the marker ORCHID-739; only inspect.", first.SessionId, first.ThreadId);
        await agent.RunAsync(new CompactThreadInputEvent
        {
            SessionId = first.SessionId, ThreadId = first.ThreadId,
            Request = new ThreadCompactionRequest
            {
                Compaction = new CompactionSpecification
                {
                    Point = new CompactAtCurrentHead(),
                    Strategy = new SummarizingCompaction()
                }
            }
        });
        if (recreateAgent)
        {
            await agent.DisposeAsync();
            agent = await Build("replacement-agent");
        }
        await agent.RunAsync("What do you remember?", first.SessionId, first.ThreadId);
        var request = client.Requests.Last();
        Assert.Contains(request, m => m.Role == ChatRole.Assistant && m.Text == CaptureClient.Summary);
        Assert.Contains(request, m => m.Role == ChatRole.User && m.Text == "What do you remember?");
        Assert.DoesNotContain(request, m => m.Text == "Remember the marker ORCHID-739; only inspect.");
        await agent.DisposeAsync();
    }

    private sealed class CaptureClient : IChatClient
    {
        internal const string Summary = "## Goal\nInspection complete.\n## Important facts\nUser marker: ORCHID-739. No edits made.\n## Remaining work\n(none)";
        internal List<ChatMessage[]> Requests { get; } = [];
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Summary)) { FinishReason = ChatFinishReason.Stop });
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToArray());
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Recorded.") { FinishReason = ChatFinishReason.Stop };
            await Task.CompletedTask;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(HPD.Agent.Providers.ProviderClientExecutionIdentity)
                ? HPD.Agent.Providers.ProviderClientExecutionIdentity.CreateSafe("test", "platform",
                    HPD.Agent.Providers.ProviderClientFamily.Chat, "test", "test-chat", "test-usage") : null;
        public void Dispose() { }
    }
}
