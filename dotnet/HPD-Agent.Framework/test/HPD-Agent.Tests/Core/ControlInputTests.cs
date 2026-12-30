using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;

namespace HPD.Agent.Tests.Core;

public sealed class ControlInputTests
{
    [Fact]
    public async Task CancelInput_CancelsARunningExecutionById()
    {
        var client = new BlockingChatClient();
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("cancel-input-test", new AgentConfig { Name = "cancel-input-test" }
                .WithChatClient(client))
            .BuildAsync();
        var created = (await agent.CreateSessionAsync()).Key;
        var sessionId = created.SessionId;
        var started = new TaskCompletionSource<MessageTurnStartedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = agent.Subscribe<MessageTurnStartedEvent>(evt => started.TrySetResult(evt));

        var run = agent.RunAsync("block", sessionId: sessionId);
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var execution = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var result = await agent.RunAsync(new CancelInputEvent
        {
            SessionId = sessionId,
            ThreadId = created.ThreadId,
            ThreadExecutionId = execution.ThreadExecutionId,
            Reason = "stop pressed"
        });

        var control = Assert.IsType<AgentInputResult.Control>(result);
        Assert.Equal(AgentInputDisposition.Accepted, control.Disposition);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        // The run can end before the client has seen the cancellation.
        await client.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CancelInput_RequiresExactlyOneTarget()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("cancel-target-test", new AgentConfig { Name = "cancel-target-test" }
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () => await agent.RunAsync(new CancelInputEvent()));
        await Assert.ThrowsAsync<ArgumentException>(async () => await agent.RunAsync(new CancelInputEvent
        {
            SessionId = "s",
            ThreadId = "main",
            ThreadExecutionId = "execution",
            OperationId = "operation"
        }));
    }

    [Fact]
    public async Task RespondInput_ForUnknownRequest_ReportsItWasNotAccepted()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("respond-input-test", new AgentConfig { Name = "respond-input-test" }
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();

        var result = await agent.RunAsync(new RespondInputEvent
        {
            Response = new PermissionResponseEvent("missing-request", "Permissions", "allow_once")
        });

        var responded = Assert.IsType<AgentInputResult.Responded>(result);
        Assert.False(responded.Result.Accepted);
        Assert.Equal("missing-request", responded.Result.RequestId);
    }

    [Fact]
    public async Task RespondInput_RejectsAnEventThatIsNotAResponse()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("respond-type-test", new AgentConfig { Name = "respond-type-test" }
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () => await agent.RunAsync(new RespondInputEvent
        {
            Response = new TextDeltaEvent("not a response", "message")
        }));
    }

    private sealed class BlockingChatClient : IChatClient
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) { CancellationObserved.TrySetResult(); throw; }
            throw new InvalidOperationException("unreachable");
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) { CancellationObserved.TrySetResult(); throw; }
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ProviderClientExecutionIdentity)
                ? new ProviderClientExecutionIdentity
                {
                    ProviderKey = "test",
                    BackendKey = "local",
                    Family = ProviderClientFamily.Chat,
                    ModelName = "blocking",
                    OperationAdapterKey = "test/chat",
                    UsageSemanticsKey = "test",
                    SafeConfigurationFingerprint = "test-fixture"
                }
                : serviceType == typeof(ChatClientMetadata)
                    ? new ChatClientMetadata("blocking", null, "blocking")
                    : null;

        public void Dispose() { }
    }
}
