using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;

namespace HPD.Agent.Tests.Core;

public sealed class RuntimeThreadConcurrencyTests
{
    [Fact]
    public async Task DifferentThreads_RunConcurrently()
    {
        var client = new RendezvousChatClient(expected: 2);
        await using var agent = await BuildAsync(client);
        var first = await agent.CreateSessionAsync();
        var second = await agent.CreateSessionAsync();

        var runs = Task.WhenAll(
            agent.RunAsync("first", sessionId: first),
            agent.RunAsync("second", sessionId: second));

        // Each turn waits until both are in the model at once; a serial runtime would never get there.
        await client.AllEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await runs.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, client.MaxConcurrent);
    }

    [Fact]
    public async Task OneThread_RunsOneInputAtATime()
    {
        var client = new RendezvousChatClient(expected: 1);
        await using var agent = await BuildAsync(client);
        var session = await agent.CreateSessionAsync();

        await Task.WhenAll(
            agent.RunAsync("first", sessionId: session),
            agent.RunAsync("second", sessionId: session)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, client.MaxConcurrent);
    }

    private static Task<AgentRuntime> BuildAsync(IChatClient client) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("concurrency", new AgentConfig
            {
                Name = "concurrency",
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            })
            .BuildAsync();

    /// <summary>Holds each call until <c>expected</c> calls are in flight, and records the peak.</summary>
    private sealed class RendezvousChatClient(int expected) : IChatClient
    {
        private int _inFlight;
        private int _max;
        public TaskCompletionSource AllEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MaxConcurrent => Volatile.Read(ref _max);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            try { return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            try { yield return new ChatResponseUpdate(ChatRole.Assistant, "ok"); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        private async Task EnterAsync(CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen) { }
            if (now >= expected)
                AllEntered.TrySetResult();
            await AllEntered.Task.WaitAsync(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("rendezvous", null, "test-model") : null;

        public void Dispose() { }
    }
}
