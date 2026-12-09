using System.Text.Json;
using FluentAssertions;
using HPD.Agent.Bots.Slack;
using HPD.Agent.Bots.Slack.SocketMode;
using HPD.Agent.Bots.Tests.TestInfrastructure;
using HPD.Agent.Channels;
using HPD.Agent.Secrets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace HPD.Agent.Bots.Tests.Unit.SlackAdapter;

using SlackBot = HPD.Agent.Bots.Slack.SlackBot;

/// <summary>
/// The Slack bot on runtime channels, end to end: Slack events in through Socket Mode envelopes, a real runtime with a
/// scripted model, and the Slack Web API answered in memory.
/// </summary>
public sealed class SlackBotChannelsTests
{
    private const string Team = "T1";

    private static SlackBot Bot(AgentRuntime runtime, FakeSlackApi slack, Action<SlackBotConfig>? configure = null)
    {
        var config = new SlackBotConfig
        {
            SigningSecret = "secret",
            BotToken = "xoxb-test",
            Binding = new ChannelBinding.Agent(BotTestRuntime.AgentId),
        };
        configure?.Invoke(config);
        var options = Options.Create(config);
        return new SlackBot(options, TestHosts.For(runtime), new SlackApiClient(options, new ExplicitSecretResolver(), slack));
    }

    private static SlackSocketEnvelope Event(string eventJson) =>
        new("env", "events_api", JsonDocument.Parse($$"""
            { "type": "event_callback", "team_id": "{{Team}}", "event": {{eventJson}} }
            """).RootElement, null, null);

    private static SlackSocketEnvelope Interactive(string payloadJson) =>
        new("env-i", "interactive", JsonDocument.Parse(payloadJson).RootElement, null, null);

    private static string Message(string type, string ts, string? threadTs = null, string channel = "C1", string channelType = "channel", string text = "hi", string files = "") =>
        $$"""
        {
            "type": "{{type}}", "user": "U1", "text": "{{text}}", "channel": "{{channel}}", "channel_type": "{{channelType}}",
            "ts": "{{ts}}"{{(threadTs is null ? "" : $", \"thread_ts\": \"{threadTs}\"")}}{{files}}
        }
        """;

    private static SlackSocketEnvelope BlockAction(string actionId, string value, string actionTs = "500.1") =>
        Interactive($$"""
            {
                "type": "block_actions", "trigger_id": "trig-1",
                "user": { "id": "U1", "name": "ada", "team_id": "{{Team}}" },
                "actions": [ { "action_id": "{{actionId}}", "block_id": "b", "type": "button", "value": "{{value}}", "action_ts": "{{actionTs}}" } ]
            }
            """);

    private static async Task SendAsync(SlackBot bot, SlackSocketEnvelope envelope)
    {
        (await bot.HandleSocketEnvelopeAsync(envelope, CancellationToken.None)).Should().BeTrue();
        await bot.Channels.WhenQueuedWorkDoneAsync();
    }

    private static async Task WaitForAsync(FakeSlackApi slack, string method, Func<FakeSlackApi.SlackCall, bool> match, string because)
    {
        try
        {
            await BotTestRuntime.WaitUntilAsync(() => slack.CallsTo(method).Any(match), because);
        }
        catch (TimeoutException timeout)
        {
            var calls = string.Join("\n", slack.Calls.Select(call => $"{call.Method}: {call.Text}"));
            throw new TimeoutException($"{timeout.Message} Slack calls:\n{calls}");
        }
    }

    // The placeholder's Stop button is gone once the turn finished.
    private static Task WaitForFinishedAsync(FakeSlackApi slack, string text) =>
        WaitForAsync(slack, "chat.update", call => call.Text.Contains(text, StringComparison.Ordinal) &&
                                                   !call.Body.Contains(SlackBot.StopActionId, StringComparison.Ordinal),
            $"the placeholder shows '{text}' without its Stop button");

    private static IEnumerable<JsonElement> Buttons(FakeSlackApi.SlackCall call) =>
        call.Json.GetProperty("blocks").EnumerateArray()
            .Where(block => block.GetProperty("type").GetString() == "actions")
            .SelectMany(block => block.GetProperty("elements").EnumerateArray());

    // ── ClientInputId ────────────────────────────────────────────────────────

    [Fact]
    public async Task MessageAndAppMentionOfOneMessage_AreAdmittedOnce()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var slack = new FakeSlackApi();
        await using var bot = Bot(runtime, slack);

        await SendAsync(bot, Event(Message("message", "100.1")));
        await SendAsync(bot, Event(Message("app_mention", "100.1")));
        await WaitForFinishedAsync(slack, "Hello");

        client.Calls.Should().Be(1);
        slack.CallsTo("chat.postMessage").Should().ContainSingle("only the placeholder is posted");
        slack.CallsTo("reactions.add").Should().BeEmpty("a duplicate is neither joined nor acknowledged");
        var input = client.Requests.Single().Last(message => message.Role == ChatRole.User);
        input.Text.Should().Contain("hi");
    }

    [Fact]
    public void InputIds_NameTheMessageOrTheSlashCommand()
    {
        SlackInputId.ForMessage("C1", "100.1").Should().Be("slack:C1:100.1");
        SlackInputId.ForCommand("trig-9").Should().Be("slack:cmd:trig-9");
        SlackInputId.TryParseMessage("slack:C1:100.1", out var channel, out var ts).Should().BeTrue();
        (channel, ts).Should().Be(("C1", "100.1"));
        SlackInputId.TryParseMessage("slack:cmd:trig-9", out _, out _).Should().BeFalse();
        new SlackConversation(Team, "C1", "100.1").Key.Should().Be(new ChannelKey("slack", "T1:C1:100.1"));
        SlackConversation.TryParse(new ChannelKey("slack", "T1:D1:")).Should().Be(new SlackConversation(Team, "D1", ""));
    }

    // ── Reply target and joined messages ─────────────────────────────────────

    [Fact]
    public async Task MessageJoinedIntoTheRunningTurn_GetsAReaction_AndNoReplyOfItsOwn()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var slack = new FakeSlackApi();
        await using var bot = Bot(runtime, slack);

        await SendAsync(bot, Event(Message("message", "100.1")));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Event(Message("message", "100.2", threadTs: "100.1", text: "and this")));
        client.Release();
        await WaitForFinishedAsync(slack, "Hello");

        var reaction = slack.CallsTo("reactions.add").Should().ContainSingle().Subject.Json;
        reaction.GetProperty("timestamp").GetString().Should().Be("100.2");
        reaction.GetProperty("name").GetString().Should().Be(SlackBot.JoinedReaction);
        var posts = slack.CallsTo("chat.postMessage");
        Buttons(posts[0]).Single().GetProperty("action_id").GetString().Should().Be(SlackBot.StopActionId, "the turn posted one placeholder");
        posts.Should().OnlyContain(call => call.Json.GetProperty("thread_ts").GetString() == "100.1",
            "the turn replies in the first message's thread");
        posts.Skip(1).Should().NotContain(call => call.Body.Contains(SlackBot.StopActionId, StringComparison.Ordinal),
            "the joined message starts no turn of its own");
    }

    [Fact]
    public async Task MessageRefusedWhileBusy_IsToldSoPrivately()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var slack = new FakeSlackApi();
        await using var bot = Bot(runtime, slack, config => config.WhenBusy = AgentBusyBehavior.Reject);

        await SendAsync(bot, Event(Message("message", "100.1")));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Event(Message("message", "100.2", threadTs: "100.1")));
        client.Release();

        var told = slack.CallsTo("chat.postEphemeral").Should().ContainSingle().Subject.Json;
        told.GetProperty("user").GetString().Should().Be("U1");
        told.GetProperty("channel").GetString().Should().Be("C1");
    }

    // ── Stop ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task StopButtonOnThePlaceholder_InterruptsTheTurn()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var slack = new FakeSlackApi();
        await using var bot = Bot(runtime, slack);

        await SendAsync(bot, Event(Message("message", "100.1")));
        await WaitForAsync(slack, "chat.postMessage", _ => true, "the placeholder was posted");
        var stop = Buttons(slack.CallsTo("chat.postMessage").Single()).Single();
        stop.GetProperty("action_id").GetString().Should().Be(SlackBot.StopActionId);
        stop.GetProperty("value").GetString().Should().StartWith("T1:C1:100.1|");

        await SendAsync(bot, BlockAction(SlackBot.StopActionId, stop.GetProperty("value").GetString()!));

        await WaitForFinishedAsync(slack, "_(stopped)_");
    }

    // ── Attachments ──────────────────────────────────────────────────────────

    [Fact]
    public async Task SharedFiles_AreDownloadedWithTheBotToken_IntoTheInput()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var slack = new FakeSlackApi();
        const string url = "https://files.slack.com/files-pri/T1-F1/download/notes.txt";
        slack.Files[url] = "hello"u8.ToArray();
        await using var bot = Bot(runtime, slack, config => config.MaxAttachmentBytes = 1024);
        var files = $$"""
            , "subtype": "file_share", "files": [
                { "id": "F1", "name": "notes.txt", "mimetype": "text/plain", "url_private_download": "{{url}}", "size": 5 },
                { "id": "F2", "name": "huge.bin", "mimetype": "application/octet-stream", "url_private_download": "https://files.slack.com/huge", "size": 999999 }
            ]
            """;

        await SendAsync(bot, Event(Message("message", "100.1", text: "read this", files: files)));
        await WaitForFinishedAsync(slack, "Hello");

        slack.CallsTo(url).Should().ContainSingle().Which.Authorization.Should().Be("Bearer xoxb-test");
        slack.CallsTo("https://files.slack.com/huge").Should().BeEmpty("a file over the limit is not downloaded");
        var input = client.Requests.Single().Last(message => message.Role == ChatRole.User);
        var data = input.Contents.OfType<DataContent>().Should().ContainSingle().Subject;
        data.Name.Should().Be("notes.txt");
        data.MediaType.Should().Be("text/plain");
        data.Data.ToArray().Should().Equal("hello"u8.ToArray());
        input.Text.Should().Contain("[Attached but not read: huge.bin]");
    }

    // ── Native streaming ─────────────────────────────────────────────────────

    [Fact]
    public async Task AssistantThread_StreamsNatively_ToTheUserWhoseMessageStartedTheTurn()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var slack = new FakeSlackApi();
        await using var bot = Bot(runtime, slack, config => config.UseNativeStreaming = true);

        await SendAsync(bot, Event(Message("message", "200.2", threadTs: "200.1", channel: "D1", channelType: "im")));
        await WaitForAsync(slack, "chat.stopStream", _ => true, "the stream stopped");

        var start = slack.CallsTo("chat.startStream").Should().ContainSingle().Subject.Json;
        start.GetProperty("channel_id").GetString().Should().Be("D1");
        start.GetProperty("thread_ts").GetString().Should().Be("200.1");
        start.GetProperty("recipient_user_id").GetString().Should().Be("U1");
        start.GetProperty("recipient_team_id").GetString().Should().Be(Team);
        var streamed = slack.CallsTo("chat.appendStream").Concat(slack.CallsTo("chat.stopStream"))
            .Select(call => call.Json.TryGetProperty("markdown_text", out var text) ? text.GetString() : "");
        string.Concat(streamed).Should().Be("Hello");
        slack.CallsTo("chat.postMessage").Should().BeEmpty();
    }

    [Fact]
    public async Task ChannelThread_PostsAndEditsAPlaceholder_EvenWithNativeStreaming()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var slack = new FakeSlackApi();
        await using var bot = Bot(runtime, slack, config => config.UseNativeStreaming = true);

        await SendAsync(bot, Event(Message("message", "100.1")));
        await WaitForFinishedAsync(slack, "Hello");

        slack.CallsTo("chat.startStream").Should().BeEmpty();
    }

    // ── Requests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Request_IsPostedWithButtons_AndAChoiceClickAnswersIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var slack = new FakeSlackApi();
        await using var bot = Bot(runtime, slack);
        var key = new SlackConversation(Team, "C1", "100.1").Key;
        var channel = await bot.Channels.OpenAsync(key);
        AgentQuestion[] questions = [new("env", "Which environment?", Options: [new("staging", "Staging")])];

        var asked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel), new UserQuestionRequestEvent("q1", "AskUser", questions));
        await WaitForAsync(slack, "chat.postMessage", _ => true, "the request was posted");
        var posted = slack.CallsTo("chat.postMessage").Single();
        posted.Json.GetProperty("thread_ts").GetString().Should().Be("100.1");
        Buttons(posted).Select(button => button.GetProperty("action_id").GetString())
            .Should().Equal(SlackBot.AnswerActionId, "hpd:req:discuss", "hpd:req:dismiss");

        await SendAsync(bot, BlockAction("hpd:req:dismiss", "T1:C1:100.1|q1"));

        (await asked.WaitAsync(BotTestRuntime.Wait)).Outcome.Should().Be(QuestionOutcome.Dismissed);
        await WaitForAsync(slack, "chat.update", call => call.Text.Contains("Answered by <@U1>.", StringComparison.Ordinal),
            "the request message shows who answered");
    }

    [Fact]
    public async Task Request_AnswerFormSubmission_AnswersItsQuestions()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var slack = new FakeSlackApi();
        await using var bot = Bot(runtime, slack);
        var key = new SlackConversation(Team, "C1", "100.1").Key;
        var channel = await bot.Channels.OpenAsync(key);
        AgentQuestion[] questions =
        [
            new("env", "Which environment?", Options: [new("staging", "Staging"), new("prod", "Production")]),
            new("why", "Why?")
        ];

        var asked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel), new UserQuestionRequestEvent("q2", "AskUser", questions));
        await WaitForAsync(slack, "chat.postMessage", _ => true, "the request was posted");

        await SendAsync(bot, BlockAction(SlackBot.AnswerActionId, "T1:C1:100.1|q2"));
        await WaitForAsync(slack, "views.open", _ => true, "the answer form opened");
        var view = slack.CallsTo("views.open").Single().Json.GetProperty("view");
        view.GetProperty("callback_id").GetString().Should().Be(SlackBot.AnswerCallbackId);
        view.GetProperty("private_metadata").GetString().Should().Be("T1:C1:100.1|q2");
        var inputs = view.GetProperty("blocks").EnumerateArray().Where(block => block.GetProperty("type").GetString() == "input").ToList();
        inputs.Select(block => block.GetProperty("element").GetProperty("type").GetString())
            .Should().Equal("static_select", "plain_text_input");

        await SendAsync(bot, Interactive("""
            {
                "type": "view_submission", "trigger_id": "trig-2",
                "user": { "id": "U1", "name": "ada" },
                "view": {
                    "id": "V1", "type": "modal", "callback_id": "hpd:answer", "private_metadata": "T1:C1:100.1|q2",
                    "state": { "values": {
                        "q0": { "env": { "type": "static_select", "value": null, "selected_option": { "text": { "type": "plain_text", "text": "Staging" }, "value": "staging" } } },
                        "q1": { "why": { "type": "plain_text_input", "value": "release day" } }
                    } }
                }
            }
            """));

        var answered = await asked.WaitAsync(BotTestRuntime.Wait);
        answered.Outcome.Should().Be(QuestionOutcome.Answered);
        answered.Answers.Single(answer => answer.QuestionId == "env").SelectedOptionIds.Should().Equal("staging");
        answered.Answers.Single(answer => answer.QuestionId == "why").CustomText.Should().Be("release day");
    }

    [Fact]
    public void RequestMessage_RendersEveryKindOfPrompt()
    {
        var key = new SlackConversation(Team, "C1", "100.1").Key;
        var evt = new UserQuestionRequestEvent("r1", "source", []);
        ChannelRequestPrompt Prompt(string title, ChannelRequestChoice[] choices, AgentQuestion[]? questions = null, bool answerable = true) =>
            new(title, "Some <detail> & more", choices, questions ?? [], answerable) { CreateChoiceResponse = _ => throw new NotSupportedException() };
        IEnumerable<(string? Id, string? Style)> ButtonsOf(IReadOnlyList<SlackBlock> blocks) =>
            blocks.OfType<SlackActionsBlock>().SelectMany(block => block.Elements).Select(button => ((string?)button.ActionId, button.Style));

        // Permission: approve, deny and other choices, styled by kind.
        var (text, blocks) = SlackBot.BuildRequestMessage(new BotRequest(key, "r1", Prompt("Erase",
        [
            new("allow", "Allow", ChannelRequestChoiceKind.Approve),
            new("deny", "Deny", ChannelRequestChoiceKind.Deny),
            new("tell", "Tell it what to do", ChannelRequestChoiceKind.Other)
        ]), evt, false, null));
        text.Should().Be("*Erase*\nSome &lt;detail&gt; &amp; more");
        ButtonsOf(blocks).Should().Equal(("hpd:req:allow", "primary"), ("hpd:req:deny", "danger"), ("hpd:req:tell", null));
        blocks.OfType<SlackActionsBlock>().Single().Elements.Should().OnlyContain(button => button.Value == "T1:C1:100.1|r1");

        // Question, and a subagent's question: an Answer button, its questions listed, and its choices.
        AgentQuestion[] questions = [new("env", "Which environment?")];
        (text, blocks) = SlackBot.BuildRequestMessage(new BotRequest(key, "r2", Prompt("Question from a subagent",
            [new("discuss", "Discuss", ChannelRequestChoiceKind.Other), new("dismiss", "Dismiss", ChannelRequestChoiceKind.Deny)], questions),
            evt, true, null));
        text.Should().Contain("• Which environment?");
        ButtonsOf(blocks).Select(button => button.Id).Should().Equal(SlackBot.AnswerActionId, "hpd:req:discuss", "hpd:req:dismiss");
        blocks.OfType<SlackContextBlock>().Should().ContainSingle("a subagent's request says so");

        // Client tool: decline only.
        (_, blocks) = SlackBot.BuildRequestMessage(new BotRequest(key, "r3", Prompt("OpenFile",
            [new("decline", "Decline", ChannelRequestChoiceKind.Deny)]), evt, false, null));
        ButtonsOf(blocks).Select(button => button.Id).Should().Equal("hpd:req:decline");

        // Not answerable here, or no prompt at all: shown without controls.
        (_, blocks) = SlackBot.BuildRequestMessage(new BotRequest(key, "r4", Prompt("OpenFile", [], answerable: false), evt, false, null));
        blocks.OfType<SlackActionsBlock>().Should().BeEmpty();
        (text, blocks) = SlackBot.BuildRequestMessage(new BotRequest(key, "r5", null, evt, false, null));
        blocks.OfType<SlackActionsBlock>().Should().BeEmpty();
        text.Should().NotBeEmpty();
    }

    [Fact]
    public void Chunk_SplitsLongTextAtLineBreaks_WithinTheSectionLimit()
    {
        var text = string.Join("\n", Enumerable.Repeat(new string('x', 999), 7));

        var chunks = SlackBot.Chunk(text, 3000);

        chunks.Should().HaveCount(3);
        chunks.Should().OnlyContain(chunk => chunk.Length <= 3000);
        string.Join("\n", chunks).Should().Be(text);
        SlackBot.Chunk(new string('y', 7000), 3000).Select(chunk => chunk.Length).Should().Equal(3000, 3000, 1000);
    }
}
