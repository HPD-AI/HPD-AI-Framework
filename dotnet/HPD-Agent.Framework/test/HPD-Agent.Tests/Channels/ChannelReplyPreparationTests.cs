using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Channels;

/// <summary>
/// Decision D20 (b): a reply prepared before its input is sent (<see cref="AgentChannel.PrepareReplyAsync"/>) is held
/// unspoken and unrecorded, adopted by the input's turn when the request matches, and otherwise leaves no trace.
/// </summary>
public sealed class ChannelReplyPreparationTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly ChannelKey Phone = new("call", "+15550001111");
    private static readonly ChannelParticipant Caller = new("+15550001111", "Caller");

    [Fact]
    public async Task APreparedReply_IsHeldWithoutATrace_AndAdoptedByItsTurn_WithoutASecondModelCall()
    {
        var client = new ScriptedClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Phone, new ChannelOptions());
        var live = new ConcurrentQueue<AgentEvent>();
        using var watch = runtime.Subscribe<AgentEvent>(channel.Scope.SessionId, live.Enqueue);
        var journal = await JournalAsync(runtime, channel);

        await using var prepared = await channel.PrepareReplyAsync(Input("m1", "What time is it?"), Timeout.InfiniteTimeSpan);
        Assert.NotNull(prepared);
        await client.WaitForCallsAsync(1);
        await Task.Delay(50);

        // Held: no event, nothing written.
        Assert.Empty(live);
        Assert.Equal(journal.Count, (await JournalAsync(runtime, channel)).Count);
        Assert.False(prepared.Outcome.IsCompleted);

        // The same words, cased and punctuated differently, adopt it.
        await SendAndFinishAsync(channel, Input("m1", "what time is it"));

        Assert.Equal(ChannelReplyPreparationOutcome.Adopted, await prepared.Outcome.WaitAsync(Wait));
        Assert.Equal(1, client.Calls);
        var events = await JournalAsync(runtime, channel);
        Assert.Single(events.OfType<UserMessageEvent>());
        Assert.Single(events.OfType<TextMessageEndEvent>());
    }

    [Fact]
    public async Task APreparedReplyToOtherWords_IsDiscarded_AndLeavesNoTrace()
    {
        var client = new ScriptedClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Phone, new ChannelOptions());

        await using var prepared = await channel.PrepareReplyAsync(Input("m1", "I'd like"), Timeout.InfiniteTimeSpan);
        Assert.NotNull(prepared);
        await client.WaitForCallsAsync(1);

        await SendAndFinishAsync(channel, Input("m1", "I'd like Friday."));

        Assert.Equal(ChannelReplyPreparationOutcome.Discarded, await prepared.Outcome.WaitAsync(Wait));
        Assert.Equal(2, client.Calls);
        Assert.Equal("I'd like Friday.", client.Requests.Last().Last(m => m.Role == ChatRole.User).Text);
        var events = await JournalAsync(runtime, channel);
        Assert.Equal("I'd like Friday.", Assert.Single(events.OfType<UserMessageEvent>()).Text);
        Assert.Single(events.OfType<TextMessageEndEvent>());
        Assert.Single(events.OfType<TextMessageStartEvent>());
    }

    [Fact]
    public async Task NoToolRuns_BeforeTheReplyIsAdopted()
    {
        var client = new ScriptedClient { FirstCallsTool = true };
        var runs = 0;
        var tool = HPDAIFunctionFactory.Create(
            (_, _, _) =>
            {
                Interlocked.Increment(ref runs);
                return Task.FromResult<object?>("3 p.m.");
            },
            new HPDAIFunctionFactoryOptions { Name = "lookup", Description = "Looks it up." });
        await using var runtime = await BuildAsync(client, tool);
        var channel = await runtime.Channels.GetOrOpenAsync(Phone, new ChannelOptions());

        await using var prepared = await channel.PrepareReplyAsync(Input("m1", "What time is it?"), Timeout.InfiniteTimeSpan);
        Assert.NotNull(prepared);
        await client.WaitForCallsAsync(1);
        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref runs));

        await SendAndFinishAsync(channel, Input("m1", "What time is it?"));

        Assert.Equal(ChannelReplyPreparationOutcome.Adopted, await prepared.Outcome.WaitAsync(Wait));
        Assert.Equal(1, Volatile.Read(ref runs));
        Assert.Equal(2, client.Calls); // the held call, then the call after the tool
    }

    [Fact]
    public async Task WithResultShapesOn_APreparedReply_IsStillAdopted_WithoutASecondModelCall()
    {
        // 058: the turn's request carries shaped tools; the speculation shapes its own with the same cache, so the
        // turn's tools match the held reply's.
        var client = new ScriptedClient();
        var tool = HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>("3 p.m."),
            new HPDAIFunctionFactoryOptions { Name = "lookup", Description = "Looks it up." });
        await using var runtime = await BuildAsync(client, tool, showResultShape: true);
        var channel = await runtime.Channels.GetOrOpenAsync(Phone, new ChannelOptions());

        await using var prepared = await channel.PrepareReplyAsync(Input("m1", "What time is it?"), Timeout.InfiniteTimeSpan);
        Assert.NotNull(prepared);
        await client.WaitForCallsAsync(1);

        await SendAndFinishAsync(channel, Input("m1", "What time is it?"));

        Assert.Equal(ChannelReplyPreparationOutcome.Adopted, await prepared.Outcome.WaitAsync(Wait));
        Assert.Equal(1, client.Calls);
        var description = Assert.Single(Assert.Single(client.ToolDescriptions), static text => text.StartsWith("Looks it up.", StringComparison.Ordinal));
        Assert.Equal("Looks it up.\nReturns: unknown", description);
    }

    [Fact]
    public async Task AReplyNotTakenInTime_IsWithdrawn_AndTheTurnCallsTheModel()
    {
        var client = new ScriptedClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Phone, new ChannelOptions());

        await using var prepared = await channel.PrepareReplyAsync(Input("m1", "Hello"), TimeSpan.FromMilliseconds(100));
        Assert.NotNull(prepared);

        Assert.Equal(ChannelReplyPreparationOutcome.Withdrawn, await prepared.Outcome.WaitAsync(Wait));
        await SendAndFinishAsync(channel, Input("m1", "Hello"));
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task DisposingAPreparedReply_WithdrawsIt()
    {
        var client = new ScriptedClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Phone, new ChannelOptions());

        var prepared = await channel.PrepareReplyAsync(Input("m1", "Hello"), Timeout.InfiniteTimeSpan);
        Assert.NotNull(prepared);
        await prepared.DisposeAsync();

        Assert.Equal(ChannelReplyPreparationOutcome.Withdrawn, await prepared.Outcome.WaitAsync(Wait));
    }

    [Fact]
    public async Task AnInputWithoutAMessageId_CannotBePrepared()
    {
        await using var runtime = await BuildAsync(new ScriptedClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Phone, new ChannelOptions());

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await channel.PrepareReplyAsync(new ChannelInput { Sender = Caller, Text = "Hello" }, Timeout.InfiniteTimeSpan));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static ChannelInput Input(string messageId, string text) => new() { Sender = Caller, Text = text, MessageId = messageId };

    private static async Task SendAndFinishAsync(AgentChannel channel, ChannelInput input)
    {
        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(input));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
    }

    private static async Task<IReadOnlyList<AgentEvent>> JournalAsync(AgentRuntime runtime, AgentChannel channel) =>
        await runtime.SessionStore.CollectThreadEventsAsync(new ThreadKey(channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!)) ?? [];

    private static async Task<AgentRuntime> BuildAsync(
        ScriptedClient client, HPDAIFunctionFactory.HPDAIFunction? tool = null, bool? showResultShape = null)
    {
        var config = new AgentConfig
        {
            Name = "agent",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() },
            ToolOutputs = new ToolOutputSettings { ShowResultShape = showResultShape }
        };
        if (tool is not null)
            config = config.WithNativeFunction(tool);
        return await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("agent", config, isDefault: true)
            .BuildAsync();
    }

    /// <summary>Answers "ok"; with <see cref="FirstCallsTool"/>, the first call asks for the lookup tool.</summary>
    private sealed class ScriptedClient : IChatClient
    {
        private int _calls;

        public bool FirstCallsTool { get; init; }

        public int Calls => Volatile.Read(ref _calls);

        public ConcurrentQueue<IReadOnlyList<ChatMessage>> Requests { get; } = new();

        /// <summary>The descriptions of the functions each call was offered.</summary>
        public ConcurrentQueue<IReadOnlyList<string>> ToolDescriptions { get; } = new();

        public async Task WaitForCallsAsync(int count)
        {
            using var timeout = new CancellationTokenSource(Wait);
            while (Calls < count)
                await Task.Delay(10, timeout.Token);
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken))
                updates.Add(update);
            return updates.ToChatResponse();
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Enqueue([.. messages]);
            ToolDescriptions.Enqueue([.. (options?.Tools ?? []).OfType<AIFunctionDeclaration>().Select(static tool => tool.Description)]);
            var call = Interlocked.Increment(ref _calls);
            await Task.Yield();
            if (FirstCallsTool && call == 1)
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "lookup", new Dictionary<string, object?>())]);
            else
                yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("scripted", null, "test-model") : null;

        public void Dispose() { }
    }
}
