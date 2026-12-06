using System.Collections.Concurrent;
using FluentAssertions;
using HPD.Agent.Bots.Teams;
using HPD.Agent.Bots.Tests.TestInfrastructure;
using HPD.Agent.Channels;
using HPD.Agent.Permissions;
using Microsoft.Agents.Builder.App;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace HPD.Agent.Bots.Tests.Unit.TeamsBot;

/// <summary>
/// The Teams bot on runtime channels: Teams turns in, a real runtime with a scripted model, and the answer streamed into
/// the live Teams turn that sent the message.
/// </summary>
public class TeamsBotMessageTests
{
    private const string Conversation = "19:abc@thread.tacv2";

    private static HPD.Agent.Bots.Teams.TeamsBot Bot(AgentRuntime runtime, Action<TeamsBotConfig>? configure = null)
    {
        var config = new TeamsBotConfig
        {
            AppId = "app-id",
            AppPassword = "secret",
            Binding = new ChannelBinding.Agent(BotTestRuntime.AgentId),
        };
        configure?.Invoke(config);
        return new HPD.Agent.Bots.Teams.TeamsBot(Options.Create(config), TestHosts.For(runtime));
    }

    [Fact]
    public async Task EmptyMessage_ReturnsFalseWithoutStartingStream()
    {
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient());
        await using var bot = Bot(runtime);
        var turn = new FakeTeamsTurn { Text = "   " };

        var processed = await bot.ProcessMessageAsync(turn, CancellationToken.None);

        processed.Should().BeFalse();
        turn.InformativeUpdates.Should().BeEmpty();
        turn.EndStreamCalls.Should().Be(0);
    }

    [Fact]
    public async Task Message_StreamsTheAnswerIntoItsTeamsTurn_AndEndsTheStream()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        await using var bot = Bot(runtime);
        var turn = new FakeTeamsTurn { Text = "hello", ActivityId = "a1" };

        var processed = await bot.ProcessMessageAsync(turn, CancellationToken.None).WaitAsync(BotTestRuntime.Wait);

        processed.Should().BeTrue();
        turn.InformativeUpdates.Should().Equal("Thinking...");
        string.Concat(turn.TextChunks).Should().Be("Hello");
        turn.EndStreamCalls.Should().Be(1);
        var input = client.Requests.Single().Last(message => message.Role == ChatRole.User);
        input.Text.Should().Contain("hello");
    }

    [Fact]
    public async Task RedeliveredActivity_IsAdmittedOnce()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        await using var bot = Bot(runtime);

        (await bot.ProcessMessageAsync(new FakeTeamsTurn { Text = "hello", ActivityId = "a1" }, CancellationToken.None)
            .WaitAsync(BotTestRuntime.Wait)).Should().BeTrue();
        var again = new FakeTeamsTurn { Text = "hello", ActivityId = "a1" };
        (await bot.ProcessMessageAsync(again, CancellationToken.None).WaitAsync(BotTestRuntime.Wait)).Should().BeFalse();

        client.Calls.Should().Be(1);
        again.InformativeUpdates.Should().BeEmpty();
        TeamsInputId.ForMessage(Conversation, "a1").Should().Be($"teams:{Conversation}:a1");
        new TeamsConversation(Conversation).Key.Should().Be(new ChannelKey("teams", Conversation));
    }

    [Fact]
    public async Task MessageJoinedIntoTheRunningTurn_IsAnsweredByThatTurnsStream()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        await using var bot = Bot(runtime);
        var first = new FakeTeamsTurn { Text = "hello", ActivityId = "a1" };
        var second = new FakeTeamsTurn { Text = "and this", ActivityId = "a2" };

        var running = bot.ProcessMessageAsync(first, CancellationToken.None);
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        (await bot.ProcessMessageAsync(second, CancellationToken.None).WaitAsync(BotTestRuntime.Wait)).Should().BeTrue();
        client.Release();
        (await running.WaitAsync(BotTestRuntime.Wait)).Should().BeTrue();

        second.InformativeUpdates.Should().BeEmpty("a joined message gets no reply of its own");
        second.TextChunks.Should().BeEmpty();
        second.Texts.Should().BeEmpty();
        string.Concat(first.TextChunks).Should().StartWith("Hel");
        first.EndStreamCalls.Should().Be(1);
    }

    [Fact]
    public async Task MessageRefusedWhileBusy_IsToldSo()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        await using var bot = Bot(runtime, config => config.WhenBusy = AgentBusyBehavior.Reject);
        var second = new FakeTeamsTurn { Text = "and this", ActivityId = "a2" };

        var running = bot.ProcessMessageAsync(new FakeTeamsTurn { Text = "hello", ActivityId = "a1" }, CancellationToken.None);
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await bot.ProcessMessageAsync(second, CancellationToken.None).WaitAsync(BotTestRuntime.Wait);
        client.Release();
        await running.WaitAsync(BotTestRuntime.Wait);

        second.Texts.Should().ContainSingle().Which.Should().Contain("still answering");
        second.InformativeUpdates.Should().BeEmpty();
    }

    [Fact]
    public async Task PersistsTeamsMetadata_OnTheConversationsSession()
    {
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient());
        await using var bot = Bot(runtime);
        var turn = new FakeTeamsTurn
        {
            Text = "hello",
            ActivityId = "a1",
            ServiceUrl = "https://smba.trafficmanager.net/amer/",
            TenantId = "tenant-1",
            Values = new Dictionary<string, string>
            {
                ["channelData.team.id"] = "team-1",
                ["channelData.channel.id"] = "channel-1"
            }
        };

        await bot.ProcessMessageAsync(turn, CancellationToken.None).WaitAsync(BotTestRuntime.Wait);

        var channel = await bot.Channels.OpenAsync(new TeamsConversation(Conversation).Key);
        var session = await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId);
        session!.Metadata["teams.serviceUrl"].Should().Be(turn.ServiceUrl);
        session.Metadata["teams.conversationId"].Should().Be(Conversation);
        session.Metadata["teams.tenantId"].Should().Be("tenant-1");
        session.Metadata["teams.channelContext"].Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["teamId"] = "team-1",
            ["channelId"] = "channel-1"
        });
    }

    [Fact]
    public async Task InputFiles_AreSentAsTheMessagesContents()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        await using var bot = Bot(runtime);
        var fileBytes = new byte[] { 0x01, 0x02, 0x03 };
        var turn = new FakeTeamsTurn
        {
            Text = "describe this",
            ActivityId = "a1",
            InputFiles = [new InputFile(BinaryData.FromBytes(fileBytes), "image/png") { Filename = "image.png" }]
        };

        (await bot.ProcessMessageAsync(turn, CancellationToken.None).WaitAsync(BotTestRuntime.Wait)).Should().BeTrue();

        var userMessage = client.Requests.Single().Last(message => message.Role == ChatRole.User);
        userMessage.Text.Should().Contain("describe this");
        var data = userMessage.Contents.OfType<DataContent>().Should().ContainSingle().Which;
        data.Name.Should().Be("image.png");
        data.MediaType.Should().Be("image/png");
        data.Data.ToArray().Should().Equal(fileBytes);
    }

    [Fact]
    public async Task PermissionRequest_IsACardInTheLiveTurn_AndItsChoiceAnswersIt()
    {
        var feature = new RequestFeature();
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client, feature);
        await using var bot = Bot(runtime);
        var turn = new FakeTeamsTurn { Text = "hello", ActivityId = "a1" };

        var running = bot.ProcessMessageAsync(turn, CancellationToken.None);
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        var channel = await bot.Channels.OpenAsync(new TeamsConversation(Conversation).Key);
        var asked = feature.Context.RequestAsync<PermissionRequestEvent, PermissionResponseEvent>(
            BotTestRuntime.Main(channel),
            new PermissionRequestEvent("p1", "call-1", "source", "ToolExecution", "Erase", null, null, "It deletes files.", null,
            [
                new PermissionChoice("allow", "Allow", PermissionDecisionKind.Allow),
                new PermissionChoice("deny", "Deny", PermissionDecisionKind.Deny)
            ]));
        await BotTestRuntime.WaitUntilAsync(() => !turn.Cards.IsEmpty, "the permission card was sent");

        var actions = turn.Cards.Single().Actions!.Cast<TeamsSubmitAction>().ToList();
        actions.Select(action => (action.Title, action.Style)).Should().Equal(("Allow", "positive"), ("Deny", "destructive"));
        actions[0].Data.Should().Contain("requestId", "p1").And.Contain("choiceId", "allow");

        await bot.ProcessActionAsync(new FakeTeamsTurn { Values = actions[0].Data }, CancellationToken.None);

        (await asked.WaitAsync(BotTestRuntime.Wait)).ChoiceId.Should().Be("allow");
        client.Release();
        await running.WaitAsync(BotTestRuntime.Wait);
    }

    [Fact]
    public async Task OtherRequest_IsTextSayingItCannotBeAnsweredFromTeams()
    {
        var feature = new RequestFeature();
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client, feature);
        await using var bot = Bot(runtime);
        var turn = new FakeTeamsTurn { Text = "hello", ActivityId = "a1" };

        var running = bot.ProcessMessageAsync(turn, CancellationToken.None);
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        var channel = await bot.Channels.OpenAsync(new TeamsConversation(Conversation).Key);
        _ = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel), new UserQuestionRequestEvent("q1", "AskUser", [new("env", "Which environment?")]));
        await BotTestRuntime.WaitUntilAsync(() => !turn.Texts.IsEmpty, "the request was sent as text");

        turn.Texts.Single().Should().Contain("Which environment?").And.Contain("can't be given from Teams");
        turn.Cards.Should().BeEmpty();
        client.Release();
        await running.WaitAsync(BotTestRuntime.Wait);
    }

    private sealed class FakeTeamsTurn : ITeamsTurn
    {
        private readonly ConcurrentQueue<string> _updates = new();
        private readonly ConcurrentQueue<string> _chunks = new();
        private int _endStreamCalls;

        public string Text { get; init; } = "";

        public string ConversationId { get; init; } = Conversation;

        public string ServiceUrl { get; init; } = "https://service.example/";

        public string? ActivityName { get; init; }

        public string? ActivityId { get; init; }

        public string? FromId { get; init; } = "user-1";

        public string? FromName { get; init; } = "Ada";

        public string? ReplyToId { get; init; }

        public string? TenantId { get; init; }

        public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();

        public IReadOnlyList<InputFile> InputFiles { get; init; } = [];

        public IReadOnlyList<string> InformativeUpdates => [.. _updates];

        public IReadOnlyList<string> TextChunks => [.. _chunks];

        public ConcurrentQueue<string> Texts { get; } = new();

        public ConcurrentQueue<TeamsAdaptiveCard> Cards { get; } = new();

        public int EndStreamCalls => Volatile.Read(ref _endStreamCalls);

        public Task QueueInformativeUpdateAsync(string text, CancellationToken ct)
        {
            _updates.Enqueue(text);
            return Task.CompletedTask;
        }

        public void QueueTextChunk(string text) => _chunks.Enqueue(text);

        public Task SendTextAsync(string text, CancellationToken ct)
        {
            Texts.Enqueue(text);
            return Task.CompletedTask;
        }

        public Task SendCardAsync(TeamsAdaptiveCard card, CancellationToken ct)
        {
            Cards.Enqueue(card);
            return Task.CompletedTask;
        }

        public Task EndStreamAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _endStreamCalls);
            return Task.CompletedTask;
        }
    }
}
