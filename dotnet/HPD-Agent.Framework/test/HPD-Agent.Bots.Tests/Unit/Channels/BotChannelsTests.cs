using FluentAssertions;
using HPD.Agent.Bots.Cards;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Bots.Tests.TestInfrastructure;
using HPD.Agent.Channels;

namespace HPD.Agent.Bots.Tests.Unit.Channels;

/// <summary>
/// <see cref="BotChannels"/> over a real runtime: reply targets, admissions, requests, cards, edit throttling and
/// checkpoints, seen through a recording renderer.
/// </summary>
public sealed class BotChannelsTests
{
    private static readonly ChannelKey Room = new("test", "room-1");
    private static readonly ChannelParticipant Ada = new("U1", "Ada");

    private sealed class Config : BotChannelConfig;

    private static Config Bound(AgentBusyBehavior? whenBusy = null) =>
        new() { Binding = new ChannelBinding.Agent(BotTestRuntime.AgentId), WhenBusy = whenBusy };

    private static ChannelInput Input(string id, string text = "hi") =>
        new() { Sender = Ada, Text = text, ClientInputId = id };

    private static BotChannels Bot(AgentRuntime runtime, RecordingRenderer renderer, Config? config = null, TimeSpan? editInterval = null, bool noEdits = false) =>
        new(TestHosts.For(runtime), "test", renderer, config ?? Bound(),
            new BotStreamingOptions { EditInterval = noEdits ? null : editInterval ?? TimeSpan.FromMilliseconds(500) });

    // ── Reply target ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Turn_RepliesToTheTargetOfItsFirstInput_AndShowsItsText()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var renderer = new RecordingRenderer();
        await using var bot = Bot(runtime, renderer);

        var admission = await bot.SendAsync(Room, Input("m1"), "target-1");

        admission.Should().BeOfType<AgentAdmission.Started>();
        await renderer.WaitForAsync("finish Succeeded");
        renderer.Log.Should().ContainInOrder("start target-1 live", "complete Hello", "finish Succeeded");
        var turn = renderer.Turns.Should().ContainSingle().Subject;
        turn.Inputs.Should().ContainSingle().Which.ClientInputId.Should().Be("m1");
        turn.AgentId.Should().Be(BotTestRuntime.AgentId);
        turn.Messages.Should().ContainSingle().Which.Handle.Should().Be("ph-1", "the first message takes the placeholder");
    }

    [Fact]
    public async Task SendAsync_ForAKeyOfAnotherKind_Throws()
    {
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient());
        await using var bot = Bot(runtime, new RecordingRenderer());

        var act = async () => await bot.SendAsync(new ChannelKey("other", "room-1"), Input("m1"));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    // ── Admissions ───────────────────────────────────────────────────────────

    [Fact]
    public async Task MessageJoinedIntoARunningTurn_IsOnlyAcknowledged()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var renderer = new RecordingRenderer();
        await using var bot = Bot(runtime, renderer);

        (await bot.SendAsync(Room, Input("m1"), "target-1")).Should().BeOfType<AgentAdmission.Started>();
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        var joined = await bot.SendAsync(Room, Input("m2", "also this"), "target-2");
        client.Release();

        joined.Should().BeOfType<AgentAdmission.Joined>("joining is the default busy behavior");
        await renderer.WaitForAsync("finish Succeeded");
        renderer.Log.Should().Contain("ack m2 Joined");
        renderer.Log.Count(line => line.StartsWith("start ", StringComparison.Ordinal)).Should().Be(1);
        renderer.Turns.Single().ReplyTarget.Should().Be("target-1", "a turn replies to its first input");
    }

    [Fact]
    public async Task MessageRefusedWhileBusy_IsRenderedAsRejected()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var renderer = new RecordingRenderer();
        await using var bot = Bot(runtime, renderer, Bound(AgentBusyBehavior.Reject));

        await bot.SendAsync(Room, Input("m1"));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        var refused = await bot.SendAsync(Room, Input("m2"));
        client.Release();

        refused.Should().BeOfType<AgentAdmission.Rejected>();
        renderer.Log.Should().Contain("rejected m2");
        await renderer.WaitForAsync("finish Succeeded");
        renderer.Log.Should().NotContain(line => line.StartsWith("ack ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RedeliveredMessage_IsADuplicate_AndShownOnce()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var renderer = new RecordingRenderer();
        await using var bot = Bot(runtime, renderer);

        await bot.SendAsync(Room, Input("m1"));
        await renderer.WaitForAsync("finish Succeeded");
        var again = await bot.SendAsync(Room, Input("m1"));

        again.Should().BeOfType<AgentAdmission.Duplicate>();
        client.Calls.Should().Be(1);
        renderer.Log.Count(line => line.StartsWith("start ", StringComparison.Ordinal)).Should().Be(1);
    }

    // ── Requests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Request_IsRendered_AndAChoiceAnswersIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var renderer = new RecordingRenderer();
        await using var bot = Bot(runtime, renderer);
        var channel = await bot.OpenAsync(Room);
        AgentQuestion[] questions = [new("env", "Which environment?", Options: [new("staging", "Staging"), new("prod", "Production")])];

        var asked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel), new UserQuestionRequestEvent("q1", "AskUser", questions));
        await renderer.WaitForAsync("request q1");

        var shown = renderer.Requests.Single();
        shown.Prompt!.Questions.Should().BeEquivalentTo(questions);
        shown.Prompt.Choices.Select(choice => choice.Id).Should().Equal("discuss", "dismiss");
        shown.Turn.Should().BeNull("no turn runs");
        (await bot.RespondAsync(Room, "q1", "maybe", Ada)).Status.Should().Be(AgentRespondStatus.InvalidResponse);
        (await bot.RespondAsync(Room, "nope", "dismiss", Ada)).Status.Should().Be(AgentRespondStatus.NotFound);

        var result = await bot.RespondAsync(Room, "q1", "dismiss", Ada);

        result.Status.Should().Be(AgentRespondStatus.Accepted);
        (await asked.WaitAsync(BotTestRuntime.Wait)).Outcome.Should().Be(QuestionOutcome.Dismissed);
        await renderer.WaitForAsync("closed q1 req-q1 Answered U1");
    }

    [Fact]
    public async Task Request_IsAnsweredWithItsQuestionsAnswers()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var renderer = new RecordingRenderer();
        await using var bot = Bot(runtime, renderer);
        var channel = await bot.OpenAsync(Room);
        AgentQuestion[] questions = [new("env", "Which environment?", Options: [new("staging", "Staging")])];

        var asked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel), new UserQuestionRequestEvent("q2", "AskUser", questions));
        await renderer.WaitForAsync("request q2");
        (await bot.GetPendingRequestAsync(Room, "q2")).Should().NotBeNull();

        var result = await bot.AnswerAsync(Room, "q2", [new QuestionAnswer("env", ["staging"])], Ada);

        result.Status.Should().Be(AgentRespondStatus.Accepted);
        var answered = await asked.WaitAsync(BotTestRuntime.Wait);
        answered.Outcome.Should().Be(QuestionOutcome.Answered);
        answered.Answers.Single().SelectedOptionIds.Should().Equal("staging");
        await renderer.WaitForAsync("closed q2 req-q2 Answered U1");
        (await bot.GetPendingRequestAsync(Room, "q2")).Should().BeNull();
    }

    // ── Cards ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CardArrivingWhileTextStreams_IsPostedAfterTheTextCompletes()
    {
        var client = new ScriptedChatClient { Held = true };
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(client, feature);
        var renderer = new RecordingRenderer();
        await using var bot = Bot(runtime, renderer);

        await bot.SendAsync(Room, Input("m1"));
        await renderer.WaitForAsync("update Hel");
        bot.TryGetOpen(Room, out var channel).Should().BeTrue();
        await feature.Context.PublishAsync(BotTestRuntime.Main(channel), new CardContentEvent(new CardElement("Weather")));
        await Task.Delay(200);
        renderer.Log.Should().NotContain("card Weather", "a card never goes over the text streaming");
        client.Release();

        await renderer.WaitForAsync("finish Succeeded");
        renderer.Log.Should().ContainInOrder("complete Hello", "card Weather", "finish Succeeded");
    }

    // ── Throttling ───────────────────────────────────────────────────────────

    [Fact]
    public async Task StreamedText_IsThrottled_NotDebounced()
    {
        // With an hour between edits, the first piece of text is shown at once (leading edge) and the rest only when
        // the message completes.
        var client = new ScriptedChatClient { Chunks = ["a", "b", "c", "d", "e"] };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var renderer = new RecordingRenderer();
        await using var bot = Bot(runtime, renderer, editInterval: TimeSpan.FromHours(1));

        await bot.SendAsync(Room, Input("m1"));
        await renderer.WaitForAsync("finish Succeeded");

        renderer.Log.Where(line => line.StartsWith("update ", StringComparison.Ordinal)).Should().Equal("update a");
        renderer.Log.Should().Contain("complete abcde");
    }

    [Fact]
    public async Task NoEditInterval_ShowsEachMessageOnceComplete()
    {
        var client = new ScriptedChatClient { Chunks = ["a", "b", "c"] };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var renderer = new RecordingRenderer();
        await using var bot = Bot(runtime, renderer, noEdits: true);

        await bot.SendAsync(Room, Input("m1"));
        await renderer.WaitForAsync("finish Succeeded");

        renderer.Log.Should().NotContain(line => line.StartsWith("update ", StringComparison.Ordinal));
        renderer.Log.Should().Contain("complete abc");
    }

    // ── Checkpoints ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Reopening_ReadsFromTheCheckpoint_AndShowsOnlyWhatRanWhileTheBotWasDown()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var first = new RecordingRenderer();
        await using (var bot = Bot(runtime, first))
        {
            await bot.SendAsync(Room, Input("m1"));
            await first.WaitForAsync("finish Succeeded");
        }
        var checkpoint = await runtime.ChannelStore.GetCheckpointAsync(Room);
        checkpoint.Should().NotBeNull();
        checkpoint!.AdapterState.Should().BeNull("nothing was open when the turn finished");

        // A turn runs while the bot is down.
        var channel = await runtime.Channels.GetOrOpenAsync(Room, Bound().ToChannelOptions());
        using (var reading = new CancellationTokenSource(BotTestRuntime.Wait))
        {
            var output = channel.ReadOutputAsync(ThreadSetReadStart.Live, reading.Token).GetAsyncEnumerator(reading.Token);
            await channel.SendAsync(Input("m2"));
            while (await output.MoveNextAsync() && output.Current is not ChannelOutput.TurnFinished)
            {
            }
            await output.DisposeAsync();
        }
        await channel.CloseAsync("test");

        var second = new RecordingRenderer();
        await using var restarted = Bot(runtime, second);
        await restarted.OpenAsync(Room);
        await second.WaitForAsync("finish Succeeded");

        second.Log.Should().ContainInOrder("start - history", "complete Hello", "finish Succeeded");
        second.Turns.Should().ContainSingle().Which.Inputs.Single().ClientInputId.Should().Be("m2");
    }

    [Fact]
    public async Task TurnRunningAtShutdown_IsResumedInItsPlaceholder()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var first = new RecordingRenderer();
        var bot = Bot(runtime, first);
        await bot.SendAsync(Room, Input("m1"), "target-1");
        await first.WaitForAsync("update Hel");
        await bot.DisposeAsync();

        var state = (await runtime.ChannelStore.GetCheckpointAsync(Room))!.AdapterState;
        state.Should().Contain("ph-1").And.Contain("target-1");

        var second = new RecordingRenderer();
        await using var restarted = Bot(runtime, second);
        await restarted.ResumeAsync();
        client.Release();
        await second.WaitForAsync("finish Succeeded");

        second.Log.Should().NotContain(line => line.StartsWith("start ", StringComparison.Ordinal), "a resumed turn is not started again");
        var (turn, text) = second.Completed.Should().ContainSingle().Subject;
        text.Text.Should().Be("Hello");
        text.Handle.Should().Be("ph-1", "the message goes on in the placeholder posted before the restart");
        turn.ReplyTarget.Should().Be("target-1");
        (await runtime.ChannelStore.GetCheckpointAsync(Room))!.AdapterState.Should().BeNull();
    }
}
