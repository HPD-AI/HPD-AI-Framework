using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Notifications;

/// <summary>
/// One notification mechanism for every source: a hook context tells the model something through the same dispatcher,
/// input lane and rendering background operations use, and the idle rule decides what happens when no turn is running.
/// </summary>
public sealed class AgentNotificationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private static readonly HarnessNotificationSource Desktop = AgentNotificationSource.ForHarness("computer", "desktop");

    [Fact]
    public async Task AHookContextNotification_JoinsTheRunningTurn_AndIsReadAtItsNextIteration()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Probe", "call-1");
        client.EnqueueTextResponse("done");
        var notifier = new Notifier
        {
            BeforeIteration = (context, n) => n == 0 && context.Iteration == 0
                ? context.NotifyAsync(Desktop, new ToolResultPayload(Text: "a dialog opened"))
                : ValueTask.CompletedTask
        };
        await using var world = await World.BuildAsync(client, notifier);

        await world.RunAsync("go");

        Assert.Equal(2, client.CapturedRequests.Count);
        Assert.Empty(Notifications(client.CapturedRequests[0]));
        var (call, result) = Assert.Single(Notifications(client.CapturedRequests[1]));
        Assert.Equal("harness", call.Arguments!["source"]);
        Assert.Equal("computer", call.Arguments["harness"]);
        Assert.Equal("desktop", call.Arguments["topic"]);
        Assert.Equal("a dialog opened", ResultText(result));
        await world.WaitForAsync(() => world.Delivered.Count == 1);
        // It joined the turn: no second turn was started for it.
        await Task.Delay(200);
        Assert.Equal(2, client.CapturedRequests.Count);
    }

    [Fact]
    public async Task ANotificationSentAfterAnIteration_IsInTheVeryNextRequest_AfterItsResult_AndIsNotKept()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Probe", "call-1");
        client.EnqueueTextResponse("done");
        client.EnqueueTextResponse("again");
        var notifier = new Notifier
        {
            AfterIteration = context => context.ToolResults.Count > 0
                ? context.NotifyAsync(Desktop, new ToolResultPayload(Text: "a dialog opened"), new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.NextTurn })
                : ValueTask.CompletedTask
        };
        await using var world = await World.BuildAsync(client, notifier);

        await world.RunAsync("go");
        await world.RunAsync("and now?");

        Assert.Equal(3, client.CapturedRequests.Count);
        var (_, note) = Assert.Single(Notifications(client.CapturedRequests[1]));
        Assert.Equal("a dialog opened", ResultText(note));
        // What was sent before is sent again unchanged, so a provider's cache of it holds.
        var (first, second) = (client.CapturedRequests[0].ToList(), client.CapturedRequests[1].ToList());
        Assert.Equal(first.Select(m => (m.Role, m.Text)), second.Take(first.Count).Select(m => (m.Role, m.Text)));
        Assert.True(second.FindIndex(m => m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == "call-1")) <
                    second.FindIndex(m => m.Contents.OfType<FunctionResultContent>().Any(IsNotification)));
        Assert.Empty(Notifications(client.CapturedRequests[2]));
    }

    [Fact]
    public async Task NextTurn_IsKeptWhileIdle_AndGivenToTheNextTurnBeforeItsFirstModelCall_WithoutStartingATurn()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("first");
        client.EnqueueTextResponse("second");
        var notifier = new Notifier
        {
            AfterTurn = (context, n) => n == 0
                ? context.NotifyAsync(Desktop, new ToolResultPayload(Text: "window moved"),
                    new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.NextTurn })
                : ValueTask.CompletedTask
        };
        await using var world = await World.BuildAsync(client, notifier);

        await world.RunAsync("one");
        await Task.Delay(300);
        Assert.Single(client.CapturedRequests);
        Assert.Empty(world.Delivered);

        await world.RunAsync("two");

        Assert.Equal(2, client.CapturedRequests.Count);
        var (_, result) = Assert.Single(Notifications(client.CapturedRequests[1]));
        Assert.Equal("window moved", ResultText(result));
        // Before the user's message of the turn? No: after it, and before the turn's first model call.
        var request = client.CapturedRequests[1].ToList();
        Assert.True(request.FindIndex(m => m.Role == ChatRole.User && m.Text == "two") <
                    request.FindIndex(m => m.Contents.OfType<FunctionResultContent>().Any(IsNotification)));
        await world.WaitForAsync(() => world.Delivered.Count == 1);
        Assert.Empty(world.Queued);
    }

    [Fact]
    public async Task Coalesce_KeepsOnlyTheNewestPendingNotificationOfAKey()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("first");
        client.EnqueueTextResponse("second");
        var delivery = new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.NextTurn, Coalesce = true };
        var notifier = new Notifier
        {
            AfterTurn = async (context, n) =>
            {
                if (n != 0) return;
                foreach (var state in new[] { "v1", "v2", "v3" })
                    await context.NotifyAsync(Desktop, new ToolResultPayload(Text: state), delivery);
                // Another key is another stream: it is kept beside them.
                await context.NotifyAsync(AgentNotificationSource.ForHarness("computer", "clipboard"),
                    new ToolResultPayload(Text: "copied"), delivery);
            }
        };
        await using var world = await World.BuildAsync(client, notifier);

        await world.RunAsync("one");
        await world.WaitForAsync(() => world.Suppressed.Count(s => s.Reason == "coalesced") == 2);
        await world.RunAsync("two");

        var delivered = Notifications(client.CapturedRequests[1]).Select(pair => ResultText(pair.Result)).ToList();
        Assert.Equal(["v3", "copied"], delivered);
        Assert.All(world.Suppressed.Where(s => s.Reason == "coalesced"), s => Assert.Equal(Desktop, s.Source));
    }

    [Fact]
    public async Task Drop_WhileIdle_IsSuppressedAsIdleDropped_AndNeverStartsATurn()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("first");
        client.EnqueueTextResponse("second");
        var notifier = new Notifier
        {
            AfterTurn = (context, n) => n == 0
                ? context.NotifyAsync(Desktop, new ToolResultPayload(Text: "flicker"),
                    new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.Drop })
                : ValueTask.CompletedTask
        };
        await using var world = await World.BuildAsync(client, notifier);

        await world.RunAsync("one");
        await world.WaitForAsync(() => world.Suppressed.Any(s => s.Reason == "idle-dropped"));
        await world.RunAsync("two");

        Assert.Equal(2, client.CapturedRequests.Count);
        Assert.Empty(Notifications(client.CapturedRequests[1]));
        Assert.Empty(world.Delivered);
    }

    [Fact]
    public async Task AnUnreadNextTurnNotification_ReturnsToPending_InsteadOfStartingATurn()
    {
        // The first turn's model call fails after the notification joined it, so the turn ends without reading it.
        var client = new FailingFirstCallClient();
        client.Inner.EnqueueTextResponse("second");
        var notifier = new Notifier
        {
            BeforeIteration = (context, n) => n == 0 && context.Iteration == 0
                ? context.NotifyAsync(Desktop, new ToolResultPayload(Text: "still there"),
                    new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.NextTurn })
                : ValueTask.CompletedTask
        };
        await using var world = await World.BuildAsync(client, notifier);

        await Assert.ThrowsAnyAsync<Exception>(() => world.RunAsync("one"));
        await Task.Delay(300);
        Assert.Empty(client.Inner.CapturedRequests);
        Assert.Empty(world.Delivered);

        await world.RunAsync("two");

        var (_, result) = Assert.Single(Notifications(client.Inner.CapturedRequests[0]));
        Assert.Equal("still there", ResultText(result));
        Assert.Single(client.Inner.CapturedRequests);
    }

    [Fact]
    public async Task AnUnreadStartTurnNotification_IsStillResubmitted_AndStartsATurn()
    {
        var client = new FailingFirstCallClient();
        client.Inner.EnqueueTextResponse("noted");
        var notifier = new Notifier
        {
            BeforeIteration = (context, n) => n == 0 && context.Iteration == 0
                ? context.NotifyAsync(Desktop, new ToolResultPayload(Text: "build finished"))
                : ValueTask.CompletedTask
        };
        await using var world = await World.BuildAsync(client, notifier);

        await Assert.ThrowsAnyAsync<Exception>(() => world.RunAsync("one"));
        await world.WaitForAsync(() => client.Inner.CapturedRequests.Count == 1);

        var (_, result) = Assert.Single(Notifications(client.Inner.CapturedRequests[0]));
        Assert.Equal("build finished", ResultText(result));
    }

    [Fact]
    public void RenderingGivesBothSourcesOneCallName_WithTheSourceAsArguments()
    {
        var operation = AgentNotificationDispatcher.ToNotificationMessages(new AgentNotification
        {
            NotificationId = "n-op",
            Source = AgentNotificationSource.ForOperation("op-1", "build", "completed"),
            Result = new ToolResultPayload(Text: "ok")
        });
        var harness = AgentNotificationDispatcher.ToNotificationMessages(new AgentNotification
        {
            NotificationId = "n-harness",
            Source = Desktop,
            Result = new ToolResultPayload(Text: "{\"dialog\":true}", Json: JsonDocument.Parse("{\"dialog\":true}").RootElement.Clone())
        });

        foreach (var messages in new[] { operation, harness })
        {
            Assert.Equal(2, messages.Length);
            Assert.Equal(ChatRole.Assistant, messages[0].Role);
            Assert.Equal(ChatRole.Tool, messages[1].Role);
            Assert.All(messages, message =>
            {
                Assert.Equal(AgentMessageSource.BackgroundNotification, message.GetSource());
                Assert.Equal(AgentMessageVisibility.Hidden, message.GetVisibility());
                Assert.Equal(AgentMessagePersistence.ModelContextOnly, message.GetPersistence());
            });
            var call = Assert.Single(messages[0].Contents.OfType<FunctionCallContent>());
            Assert.Equal("agent_notification", call.Name);
            Assert.True(call.CallId.Length <= 64);
            Assert.Equal(call.CallId, Assert.Single(messages[1].Contents.OfType<FunctionResultContent>()).CallId);
        }

        var operationCall = Assert.Single(operation[0].Contents.OfType<FunctionCallContent>());
        Assert.Equal(
            new Dictionary<string, object?> { ["source"] = "operation", ["operationId"] = "op-1", ["name"] = "build", ["status"] = "completed" },
            operationCall.Arguments);
        var harnessCall = Assert.Single(harness[0].Contents.OfType<FunctionCallContent>());
        Assert.Equal(
            new Dictionary<string, object?> { ["source"] = "harness", ["harness"] = "computer", ["topic"] = "desktop" },
            harnessCall.Arguments);
        Assert.IsType<JsonElement>(Assert.Single(harness[1].Contents.OfType<FunctionResultContent>()).Result);
        Assert.Throws<ArgumentException>(() => AgentNotificationDispatcher.ToNotificationMessages(new AgentNotification
        {
            NotificationId = "n-bad",
            Source = AgentNotificationSource.ForHarness(" ", "desktop")
        }));
    }

    [Fact]
    public void TheEventCodec_RoundTripsTheSourceUnionWithItsDiscriminator()
    {
        var codec = HPD.Agent.Serialization.CoreAgentEventComposition.Instance.Codec;
        var queued = new AgentNotificationQueuedEvent
        {
            Notification = new AgentNotification
            {
                NotificationId = "n-1",
                Source = Desktop,
                Summary = "dialog",
                Result = new ToolResultPayload(Text: "a dialog opened"),
                Delivery = new AgentNotificationDelivery
                {
                    DeduplicationKey = "desk", Coalesce = true, WhenIdle = AgentNotificationWhenIdle.NextTurn,
                    MinimumInterval = TimeSpan.FromSeconds(2)
                }
            },
            QueuedAt = DateTimeOffset.UnixEpoch,
            SessionId = "s",
            ThreadId = "t"
        };
        var suppressed = new AgentNotificationSuppressedEvent
        {
            Source = AgentNotificationSource.ForOperation("op-1", "build", "running"),
            NotificationId = "n-2",
            Reason = AgentNotificationSuppressionReasons.FinalDuplicate,
            SuppressedAt = DateTimeOffset.UnixEpoch
        };

        var queuedJson = codec.Serialize(queued);
        var suppressedJson = codec.Serialize(suppressed);

        Assert.Contains("\"type\":\"AGENT_NOTIFICATION_QUEUED\"", queuedJson);
        Assert.Contains("\"source\":\"harness\"", queuedJson);
        Assert.Contains("\"harness\":\"computer\"", queuedJson);
        Assert.Contains("\"type\":\"AGENT_NOTIFICATION_SUPPRESSED\"", suppressedJson);
        Assert.Contains("\"source\":\"operation\"", suppressedJson);
        var queuedBack = Assert.IsType<AgentNotificationQueuedEvent>(codec.DeserializeEvent(queuedJson));
        Assert.Equal(Desktop, queuedBack.Notification.Source);
        Assert.Equal(queued.Notification.Delivery, queuedBack.Notification.Delivery);
        Assert.Equal("a dialog opened", queuedBack.Notification.Result!.Text);
        var suppressedBack = Assert.IsType<AgentNotificationSuppressedEvent>(codec.DeserializeEvent(suppressedJson));
        Assert.Equal(suppressed.Source, suppressedBack.Source);
        Assert.Equal("final-duplicate", suppressedBack.Reason);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static bool IsNotification(FunctionResultContent content) =>
        content.CallId.StartsWith("agent_notification_", StringComparison.Ordinal);

    private static List<(FunctionCallContent Call, FunctionResultContent Result)> Notifications(IEnumerable<ChatMessage> request)
    {
        var messages = request.ToList();
        var calls = messages.SelectMany(m => m.Contents.OfType<FunctionCallContent>())
            .Where(call => call.Name == AgentNotificationDispatcher.CallName)
            .ToDictionary(call => call.CallId);
        return messages.Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Where(IsNotification)
            .Select(result => (calls[result.CallId], result))
            .ToList();
    }

    private static string ResultText(FunctionResultContent result) =>
        result.Result switch { JsonElement element => element.GetRawText(), string text => text, _ => result.Result?.ToString() ?? "" };

    /// <summary>Calls the given hooks, counting turns so a test can act in the first one only.</summary>
    private sealed class Notifier : IAgentMiddleware
    {
        private int _beforeTurns;
        private int _afterTurns;

        public Func<BeforeIterationContext, int, ValueTask>? BeforeIteration { get; init; }
        public Func<AfterMessageTurnContext, int, ValueTask>? AfterTurn { get; init; }
        public Func<AfterIterationContext, ValueTask>? AfterIteration { get; init; }

        public async Task AfterIterationAsync(AfterIterationContext context, CancellationToken cancellationToken)
        {
            if (AfterIteration is not null)
                await AfterIteration(context);
        }

        public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _beforeTurns);
            return Task.CompletedTask;
        }

        public async Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
        {
            if (BeforeIteration is not null)
                await BeforeIteration(context, Volatile.Read(ref _beforeTurns) - 1);
        }

        public async Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
        {
            var turn = Interlocked.Increment(ref _afterTurns) - 1;
            if (AfterTurn is not null)
                await AfterTurn(context, turn);
        }
    }

    /// <summary>Fails its first model call, then answers from <see cref="Inner"/>.</summary>
    private sealed class FailingFirstCallClient : IChatClient
    {
        private int _calls;

        public FakeChatClient Inner { get; } = new();

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("the model is unavailable")
                : Inner.GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("the model is unavailable")
                : Inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => Inner.Dispose();
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly ConcurrentQueue<AgentNotificationSuppressedEvent> _suppressed = new();
        private readonly ConcurrentQueue<AgentNotificationDeliveredEvent> _delivered = new();
        private readonly ConcurrentQueue<AgentNotificationQueuedEvent> _queued = new();
        private readonly List<IDisposable> _subscriptions = [];
        private string _sessionId = "";

        public AgentRuntime Runtime { get; private set; } = null!;
        public IReadOnlyList<AgentNotificationSuppressedEvent> Suppressed => _suppressed.ToArray();
        public IReadOnlyList<AgentNotificationDeliveredEvent> Delivered => _delivered.ToArray();
        public IReadOnlyList<AgentNotificationQueuedEvent> Queued => _queued.ToArray();

        public static async Task<World> BuildAsync(IChatClient client, IAgentMiddleware middleware)
        {
            var config = new AgentConfig
            {
                Name = "notified",
                Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() },
                MaxAgenticIterations = 10
            }.WithNativeFunction(HPDAIFunctionFactory.Create(
                (_, _, _) => Task.FromResult<object?>("probed"),
                new HPDAIFunctionFactoryOptions { Name = "Probe", Description = "Probes." }));
            var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
                .WithEventComposition(TestEventApplication.Composition)
                .WithMiddleware(middleware)
                .AddAgent("notified", config, isDefault: true)
                .BuildAsync();
            var world = new World { Runtime = runtime, _sessionId = (await runtime.CreateSessionAsync()).SessionId };
            world._subscriptions.Add(runtime.EventCoordinator.Subscribe<AgentNotificationSuppressedEvent>(
                evt => { world._suppressed.Enqueue(evt); return ValueTask.CompletedTask; }));
            world._subscriptions.Add(runtime.EventCoordinator.Subscribe<AgentNotificationDeliveredEvent>(
                evt => { world._delivered.Enqueue(evt); return ValueTask.CompletedTask; }));
            world._subscriptions.Add(runtime.EventCoordinator.Subscribe<AgentNotificationQueuedEvent>(
                evt => { world._queued.Enqueue(evt); return ValueTask.CompletedTask; }));
            return world;
        }

        public Task<AgentTurnResult> RunAsync(string text) =>
            Runtime.RunAsync(text, _sessionId, cancellationToken: new CancellationTokenSource(Limit).Token);

        public async Task WaitForAsync(Func<bool> condition)
        {
            var deadline = DateTimeOffset.UtcNow + Limit;
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (condition()) return;
                await Task.Delay(10);
            }
            throw new TimeoutException("The condition was not met in time.");
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var subscription in _subscriptions) subscription.Dispose();
            await Runtime.DisposeAsync();
        }
    }
}
