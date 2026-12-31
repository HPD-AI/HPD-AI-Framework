using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.Notifications;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// The rule of 067: what was sent to the model is never changed or removed, only added to. A provider reads the part of a request
/// it has seen before from its cache, and some refuse thinking whose earlier conversation changed. If one of these tests fails,
/// something edits history: put the new text at the end instead.
/// </summary>
public sealed class AppendOnlyHistoryTests : AgentTestBase
{
    private static readonly HarnessNotificationSource Desktop = AgentNotificationSource.ForHarness("computer", "desktop");

    [Fact]
    public async Task EveryRequestStartsWithTheOneBefore_AcrossTurnsAndAReload()
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var model = new Model(
            [Thought("I should look"), Signature("c2ln"), Call("c1", """{"x":1.0,"y":1e10,"z":null,"s":"a\"b\\c\né"}""")],
            [Thought("now I know"), Signature("c2ln"), new TextContent("It is "), new TextContent("blue.")],
            [Signature("b25seQ=="), Call("c2", "{}"), Call("c3", """{"q":["a","b"]}""")],
            [new TextContent("Done.")],
            [Thought("again"), Call("c4", "{}")],
            [new TextContent("Bye.")]);
        var notifies = new Notifies();

        ThreadKey key;
        await using (var agent = Agent(new Routed(model), store, notifies))
        {
            key = (await agent.CreateSessionAsync("append-only")).Key;
            await agent.RunAsync("what colour?", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
            await agent.RunAsync("and the other?", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
        }
        await using (var reloaded = Agent(new Routed(model), store, notifies))
            await reloaded.RunAsync("bye", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);

        Assert.Equal(6, model.Requests.Count);
        for (var i = 1; i < model.Requests.Count; i++)
            AssertStartsWith(model.Requests[i - 1], model.Requests[i], i);
        // One thread, one cache key, also after a reload.
        Assert.StartsWith("hpd-", Assert.Single(model.Requests.Select(static request => request.CacheKey).Distinct()));

        // The test is worth something only if the last request holds everything that used to be dropped.
        var last = string.Join("\n", model.Requests[^1].Messages);
        foreach (var expected in new[] { "note 1", "note 2", "note 3", "I should look", "now I know", "c2ln", "b25seQ==" })
            Assert.Contains(expected, last);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResultOfSeveralParts_IsTheSameInTheNextTurnAndAfterAReload(bool image)
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var model = new Model([Call("c1", "{}")], [new TextContent("a")], [new TextContent("b")], [new TextContent("c")]);
        List<AIContent> parts = [new TextContent("two files\n"), new TextContent("""{"count":2}""")];
        if (image)
            parts.Add(new DataContent(new byte[] { 1, 2, 3 }, "image/png"));
        var tool = AIFunctionFactory.Create(() => parts, "Look", "Looks.");

        ThreadKey key;
        await using (var agent = CreateAgentWithMiddlewaresAndSessionStore(DefaultConfig(), store, model, [], 5, tool))
        {
            key = (await agent.CreateSessionAsync("parts")).Key;
            await agent.RunAsync("one", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
            await agent.RunAsync("two", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
        }
        await using (var reloaded = CreateAgentWithMiddlewaresAndSessionStore(DefaultConfig(), store, model, [], 5, tool))
            await reloaded.RunAsync("three", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);

        Assert.Equal(4, model.Requests.Count);
        for (var i = 1; i < model.Requests.Count; i++)
            AssertStartsWith(model.Requests[i - 1], model.Requests[i], i);
        Assert.Contains(model.Requests[^1].Messages, static message => message.Contains("two files", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASavedNotificationComesBackAsANotification_NotAsTheUser()
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var model = new Model([Call("c1", "{}")], [new TextContent("ok")]);
        await using var agent = Agent(model, store, new Notifies());
        var key = (await agent.CreateSessionAsync("saved")).Key;
        await agent.RunAsync("go", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);

        var thread = (await store.ProjectThreadAsync(key.SessionId, key.ThreadId, ThreadProjectionPurpose.ModelContext, TestCancellationToken))!;

        var note = Assert.Single(thread.Messages, static message => message.GetSource() == AgentMessageSource.BackgroundNotification);
        Assert.Equal(ChatRole.User, note.Role);
        Assert.Equal(AgentMessageVisibility.Hidden, note.GetVisibility());
        Assert.False(note.IsFromUser());
        Assert.Equal("note 1", Assert.Single(NotificationReader.Of([note])).Text);
        Assert.Equal("go", Assert.Single(thread.Messages, static message => message.IsFromUser()).Text);
        Assert.Equal(1, await CountUserEventsAsync(store, key));
        // This client did not say that it sends a cache key.
        Assert.All(model.Requests, static request => Assert.Null(request.CacheKey));
    }

    [Fact]
    public async Task ACrashBeforeANotificationIsMarkedDelivered_NeitherLosesNorRepeatsIt()
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var model = new Model([new TextContent("one")], [new TextContent("two")], [new TextContent("three")]);
        ThreadKey key;
        await using (var agent = Agent(model, store, null))
        {
            key = (await agent.CreateSessionAsync("crash")).Key;
            await agent.RunAsync("go", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
        }
        // The crash: the note is in the thread and there is no AGENT_NOTIFICATION_DELIVERED.
        var note = AgentNotificationDispatcher.ToNotificationMessage(
            new AgentNotification { NotificationId = "n-1", Source = Desktop, Result = new ToolResultPayload(Text: "once") });
        note.MessageId = "note";
        foreach (var evt in ThreadMessageEventConverter.ToThreadEvents(key.SessionId, key.ThreadId, note))
            await store.AppendThreadEventAsync(key.SessionId, key.ThreadId, evt);

        await using var restarted = Agent(model, store, null);
        await restarted.RunAsync("and now?", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
        await restarted.RunAsync("and now?", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);

        Assert.All(model.Requests.Skip(1), static request => Assert.Single(request.Messages, static message => message.Contains("once")));
    }

    [Fact]
    public async Task ASummaryIsAskedForAtTheEndOfTheConversation_WithTheSamePromptAndTools()
    {
        var model = new Model(
            [Thought("I should look"), Call("c1", "{}")], [new TextContent("Blue.")],
            [new TextContent("## Goal\nColours")],
            [new TextContent("Done.")]);
        var (_, summary, next) = await CompactAsync(model, new SummarizingCompaction());

        AssertStartsWith(model.Requests[1], summary, 2);
        Assert.Contains("I should look", string.Join("\n", summary.Messages));
        Assert.Contains("do not call any tool", summary.Messages[^1]);
        Assert.Contains("## Exact next action", summary.Messages[^1]);
        Assert.Equal(4, model.Requests.Count);
        Assert.Equal(["assistant/: text(## Goal\nColours)", "user/: text(and the other?)"], next.Messages);
        // The next request keeps the prompt and the tools, so those are still read from the cache.
        Assert.Equal(summary.Tools, next.Tools);
        Assert.Equal(summary.Instructions, next.Instructions);
        Assert.NotNull(summary.CacheKey);
        Assert.Equal(model.Requests[1].CacheKey, summary.CacheKey);
    }

    [Fact]
    public async Task ASummaryTheModelAnswersWithAToolCall_IsMadeFromTheEvidenceInstead()
    {
        var model = new Model([new TextContent("Blue.")], [Call("c1", "{}")], [new TextContent("## Goal\nColours")], [new TextContent("Done.")]);
        await CompactAsync(model, new SummarizingCompaction());

        Assert.Equal(4, model.Requests.Count);
        Assert.Empty(model.Requests[2].Tools);
        Assert.StartsWith("system/", model.Requests[2].Messages[0]);
        Assert.Contains("## Goal", model.Requests[3].Messages[0]);
    }

    [Fact]
    public async Task EvidenceSettings_AskForTheSummaryInARequestOfItsOwn()
    {
        var model = new Model([new TextContent("Blue.")], [new TextContent("## Goal\nColours")], [new TextContent("Done.")]);
        await CompactAsync(model, new SummarizingCompaction { Evidence = new() });

        Assert.Empty(model.Requests[1].Tools);
        Assert.StartsWith("system/", model.Requests[1].Messages[0]);
    }

    private async Task<(Request First, Request Summary, Request Next)> CompactAsync(Model model, SummarizingCompaction strategy)
    {
        var config = DefaultConfig();
        config.Compaction = new CompactionSettings
        {
            Automatic = new AutomaticCompactionPolicy
            {
                Trigger = new TurnCountCompactionTrigger(2),
                Compaction = new CompactionSpecification { Point = new CompactAtCurrentHead(), Preservation = new PreservePreviousTurns(1), Strategy = strategy }
            }
        };
        await using var agent = Agent(new Routed(model), new InMemorySessionStore(TestEventApplication.Codec), null, config);
        var key = (await agent.CreateSessionAsync("compact")).Key;
        await agent.RunAsync("what colour?", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
        await agent.RunAsync("and the other?", key.SessionId, key.ThreadId, cancellationToken: TestCancellationToken);
        return (model.Requests[0], model.Requests[^2], model.Requests[^1]);
    }

    private static async Task<int> CountUserEventsAsync(InMemorySessionStore store, ThreadKey key)
    {
        var count = 0;
        await foreach (var batch in store.ReadThreadEventsAsync(key, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            count += batch.Events.Count(static evt => evt is UserMessageEvent);
        return count;
    }

    private AgentRuntime Agent(IChatClient model, ISessionStore store, IAgentMiddleware? middleware, AgentConfig? config = null) => CreateAgentWithMiddlewaresAndSessionStore(
        config ?? DefaultConfig(), store, model, middleware is null ? [] : [middleware], 5,
        AIFunctionFactory.Create((JsonElement? q) => JsonDocument.Parse("""{"seen":[1.0,"é"],"n":null}""").RootElement, "Look", "Looks."));

    private static void AssertStartsWith(Request before, Request after, int index)
    {
        Assert.True(before.Instructions == after.Instructions, $"Request {index} changed the system prompt.");
        Assert.Equal(before.Tools, after.Tools);
        Assert.True(before.Messages.Count <= after.Messages.Count, $"Request {index} dropped messages.");
        for (var i = 0; i < before.Messages.Count; i++)
        {
            Assert.True(before.Messages[i] == after.Messages[i],
                $"Request {index} changed message {i}, which was already sent.\nBefore: {before.Messages[i]}\nAfter:  {after.Messages[i]}");
        }
    }

    private static TextReasoningContent Thought(string text) => new(text);

    // As providers stream it: a piece of its own, with no text.
    private static TextReasoningContent Signature(string data) => new(string.Empty) { ProtectedData = data };

    private static FunctionCallContent Call(string id, string args) => new(id, "Look",
        JsonDocument.Parse(args).RootElement.EnumerateObject().ToDictionary(static p => p.Name, static p => (object?)p.Value.Clone()));

    private sealed class Notifies : IAgentMiddleware
    {
        private int _count;

        public async Task AfterIterationAsync(AfterIterationContext context, CancellationToken cancellationToken)
        {
            if (context.ToolResults.Count > 0)
                await context.NotifyAsync(Desktop, new ToolResultPayload(Text: $"note {++_count}"),
                    new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.NextTurn });
        }
    }

    private sealed record Request(string? Instructions, IReadOnlyList<string> Tools, IReadOnlyList<string> Messages, string? CacheKey);

    /// <summary>A provider's client that sends the thread's cache key.</summary>
    private sealed class Routed(IChatClient model) : HPD.Agent.Providers.PromptCacheKeyChatClient(model)
    {
        protected override object Apply(object? request, ChatOptions options, string key) => key;
    }

    /// <summary>Answers with a script and writes down each request in full.</summary>
    private sealed class Model(params AIContent[][] replies) : IChatClient
    {
        public List<Request> Requests { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var reply = replies[Requests.Count];
            Requests.Add(new Request(
                options?.Instructions,
                options?.Tools?.OfType<AIFunction>().Select(static tool => tool.Name + tool.Description + tool.JsonSchema.GetRawText()).ToList() ?? [],
                messages.Select(Shown).ToList(),
                options?.RawRepresentationFactory?.Invoke(this) as string));
            foreach (var content in reply)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
            }
            yield return new ChatResponseUpdate
            {
                FinishReason = reply.OfType<FunctionCallContent>().Any() ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
            };
        }

        private static string Shown(ChatMessage message) => $"{message.Role}/{message.AuthorName}: " + string.Join(" | ", message.Contents.Select(static content => content switch
        {
            TextReasoningContent thinking => $"think({thinking.Text};{thinking.ProtectedData})",
            TextContent text => $"text({text.Text})",
            FunctionCallContent call => $"call({call.CallId},{call.Name},{JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions)})",
            FunctionResultContent result => $"result({result.CallId},{ShownResult(result.Result)})",
            _ => content.GetType().Name
        }));

        // Parts are shown as parts: a provider may put them together in its own way.
        private static string? ShownResult(object? result) => result is IEnumerable<AIContent> parts
            ? string.Join(" + ", parts.Select(static part => part is TextContent text ? $"part({text.Text})" : part is DataContent data ? data.Uri : part.GetType().Name))
            : ModelHistory.TextOf(result);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
