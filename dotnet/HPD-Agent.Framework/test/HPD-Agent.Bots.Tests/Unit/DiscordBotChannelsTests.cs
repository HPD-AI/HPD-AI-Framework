using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using HPD.Agent.Bots.Discord;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Bots.Tests.TestInfrastructure;
using HPD.Agent.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HPD.Agent.Bots.Tests.Unit;

/// <summary>
/// The Discord bot on runtime channels, end to end: gateway events and interactions in through the webhook, a real
/// runtime with a scripted model, and the Discord REST API answered in memory.
/// </summary>
public sealed partial class DiscordBotChannelsTests
{
    private const string Api = "/api/v10";

    // Posted messages are numbered p1, p2, … on their own: a call sent beside them, such as a reaction, may come first.
    private static FakeHttpApi Discord()
    {
        var posted = 0;
        return new((call, n) => call switch
        {
            { Method: "GET" } when call.Path == $"{Api}/channels/t1" => """{"id":"t1","type":11,"name":"thread","parent_id":"c1"}""",
            { Method: "POST" } when ThreadPath().Match(call.Path) is { Success: true } thread => $$"""{"id":"{{thread.Groups[1].Value}}"}""",
            { Method: "POST" } when call.Path.EndsWith("/messages", StringComparison.Ordinal) => $$"""{"id":"p{{Interlocked.Increment(ref posted)}}"}""",
            { Method: "POST" } when call.Path.StartsWith($"{Api}/webhooks/", StringComparison.Ordinal) => $$"""{"id":"f{{n}}"}""",
            _ => null,
        });
    }

    [GeneratedRegex(@"/channels/[^/]+/messages/([^/]+)/threads$")]
    private static partial Regex ThreadPath();

    private static DiscordBot Bot(AgentRuntime runtime, FakeHttpApi discord, Action<DiscordBotConfig>? configure = null)
    {
        var config = new DiscordBotConfig
        {
            ApplicationId = "app1",
            BotToken = "bot-token",
            PublicKey = new string('a', 64),
            Binding = new ChannelBinding.Agent(BotTestRuntime.AgentId),
        };
        configure?.Invoke(config);
        var options = Options.Create(config);
        return new DiscordBot(options, TestHosts.For(runtime), new DiscordApiClient(options, discord));
    }

    private static string Mention(string id, string channelId = "t1", string? guildId = "g1", int channelType = 11, string content = "<@app1> hi", string attachments = "[]") =>
        $$"""
        {
          "id":"{{id}}","channel_id":"{{channelId}}",{{(guildId is null ? "" : $"\"guild_id\":\"{guildId}\",")}}
          "author":{"id":"u1","username":"ada","global_name":"Ada","bot":false},
          "content":"{{content}}","timestamp":"2024-01-01T00:00:00Z",
          "mentions":[{"id":"app1","username":"bot","global_name":null,"bot":true}],
          "attachments":{{attachments}},"channel_type":{{channelType}}
        }
        """;

    private static string SlashCommand(string id, string token) =>
        $$"""
        {
          "id":"{{id}}","application_id":"app1","type":2,"token":"{{token}}","version":1,
          "data":{"name":"ask","options":[{"name":"prompt","type":3,"value":"hello"}]},
          "guild_id":"g1","channel_id":"c1",
          "user":{"id":"u1","username":"ada","global_name":"Ada"}
        }
        """;

    private static string Click(string customId, string channelId = "t1", string interactionId = "i9") =>
        $$"""
        {
          "id":"{{interactionId}}","application_id":"app1","type":3,"token":"tok-{{interactionId}}","version":1,
          "data":{"custom_id":"{{customId}}","component_type":2},
          "guild_id":"g1","channel_id":"{{channelId}}","channel":{"id":"{{channelId}}","type":11,"parent_id":"c1"},
          "user":{"id":"u1","username":"ada","global_name":"Ada"}
        }
        """;

    private static Task SendAsync(DiscordBot bot, string json, string? gatewayEvent = "GATEWAY_MESSAGE_CREATE") =>
        RespondAsync(bot, json, gatewayEvent);

    // Sends an event or interaction and returns the bot's HTTP response body.
    private static async Task<string> RespondAsync(DiscordBot bot, string json, string? gatewayEvent = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        ctx.Request.Headers["X-Discord-Gateway-Token"] = "bot-token";
        if (gatewayEvent is not null)
            ctx.Request.Headers["X-Discord-Gateway-Event"] = gatewayEvent;
        ctx.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        ctx.Response.Body = new MemoryStream();
        await (await bot.HandleWebhookAsync(ctx)).ExecuteAsync(ctx);
        ctx.Response.StatusCode.Should().Be(200);
        await bot.Channels.WhenQueuedWorkDoneAsync();
        return Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
    }

    // The custom IDs of a call's buttons.
    private static List<string> Buttons(FakeHttpApi.HttpCall call) =>
        call.Json.TryGetProperty("components", out var rows) && rows.ValueKind == System.Text.Json.JsonValueKind.Array
            ? [.. rows.EnumerateArray().SelectMany(row => row.GetProperty("components").EnumerateArray())
                .Select(button => button.GetProperty("custom_id").GetString()!)]
            : [];

    private static Task WaitForEditAsync(FakeHttpApi discord, string path, string text) =>
        discord.WaitForAsync(call => call.Method == "PATCH" && call.Path == path && Content(call).Contains(text, StringComparison.Ordinal),
            $"{path} shows '{text}'");

    // The message text of a call, unescaped.
    private static string Content(FakeHttpApi.HttpCall call) =>
        call.Json.TryGetProperty("content", out var content) ? content.GetString() ?? "" : "";

    // The turn's placeholder, posted when it starts.
    private static int Placeholders(FakeHttpApi discord) =>
        discord.Calls.Count(call => call.Method == "POST" && Content(call) == "...");

    // ── ClientInputId ────────────────────────────────────────────────────────

    [Fact]
    public async Task RedeliveredMention_IsAdmittedOnce()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);

        await SendAsync(bot, Mention("m1"));
        await SendAsync(bot, Mention("m1"));
        await WaitForEditAsync(discord, $"{Api}/channels/t1/messages/p1", "Hello");

        client.Calls.Should().Be(1);
        discord.CallsTo("POST", $"{Api}/channels/t1/messages").Should().ContainSingle("only the placeholder is posted");
        discord.CallsTo("PUT", $"{Api}/channels").Should().BeEmpty("a duplicate is neither joined nor acknowledged");
        client.Requests.Single().Last(message => message.Role == ChatRole.User).Text.Should().Contain("hi");
    }

    [Fact]
    public void Keys_AndInputIds_NameTheConversationAndTheMessage()
    {
        new DiscordConversation("g1", "c1", "t1").Key.Should().Be(new ChannelKey("discord", "g1:c1:t1"));
        DiscordConversation.TryParse(new ChannelKey("discord", "@me:d1:")).Should().Be(new DiscordConversation("@me", "d1", ""));
        new DiscordConversation("@me", "d1", "").PostChannelId.Should().Be("d1");
        DiscordInputId.ForMessage("m1").Should().Be("discord:m1");
        DiscordInputId.ForInteraction("i1").Should().Be("discord:i:i1");
        DiscordInputId.TryParseMessage("discord:m1", out var messageId).Should().BeTrue();
        messageId.Should().Be("m1");
        DiscordInputId.TryParseMessage("discord:i:i1", out _).Should().BeFalse();
    }

    // ── Reply target ─────────────────────────────────────────────────────────

    [Fact]
    public async Task TopLevelMention_IsAnsweredInAThreadStartedFromIt()
    {
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient());
        var discord = Discord();
        await using var bot = Bot(runtime, discord);

        await SendAsync(bot, Mention("m1", channelId: "c1", channelType: 0));
        await WaitForEditAsync(discord, $"{Api}/channels/m1/messages/p1", "Hello");

        discord.CallsTo("POST", $"{Api}/channels/c1/messages/m1/threads").Should().ContainSingle()
            .Which.Body.Should().Contain("Reply to Ada");
        discord.CallsTo("POST", $"{Api}/channels/m1/messages").Should().ContainSingle("the placeholder is posted in the new thread");
    }

    [Fact]
    public async Task MessageJoinedIntoTheRunningTurn_GetsAReaction_AndNoReplyOfItsOwn()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);

        await SendAsync(bot, Mention("m1"));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Mention("m2", content: "<@app1> and this"));
        client.Release();
        await WaitForEditAsync(discord, $"{Api}/channels/t1/messages/p1", "Hello");

        discord.CallsTo("PUT", $"{Api}/channels/t1/messages/m2/reactions/").Should().ContainSingle();
        Placeholders(discord).Should().Be(1, "the joined message starts no turn of its own");
    }

    [Fact]
    public async Task SlashCommand_EditsItsDeferredResponse_AndAJoinedOneGetsAShortReply()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);

        await SendAsync(bot, SlashCommand("i1", "tok1"), gatewayEvent: null);
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, SlashCommand("i2", "tok2"), gatewayEvent: null);
        client.Release();

        await WaitForEditAsync(discord, $"{Api}/webhooks/app1/tok1/messages/@original", "Hello");
        await WaitForEditAsync(discord, $"{Api}/webhooks/app1/tok2/messages/@original", BotChannelText.Joined);
        discord.CallsTo("POST", $"{Api}/channels").Should().BeEmpty("a slash command's turn answers through its interaction");
        client.Requests.First().Last(message => message.Role == ChatRole.User).Text.Should().Contain("hello");
    }

    [Fact]
    public async Task MessageRefusedWhileBusy_IsToldSo()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        await using var bot = Bot(runtime, discord, config => config.WhenBusy = AgentBusyBehavior.Reject);

        await SendAsync(bot, Mention("m1"));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Mention("m2"));
        client.Release();

        await discord.WaitForAsync(call => call.Method == "POST" && Content(call).Contains("still answering", StringComparison.Ordinal),
            "the refusal was posted");
    }

    // ── Streaming, requests, attachments ─────────────────────────────────────

    [Fact]
    public void Registration_EditsStreamedTextEverySecond()
    {
        var services = new ServiceCollection();
        services.AddDiscordBot(config =>
        {
            config.ApplicationId = "app1";
            config.BotToken = "bot-token";
            config.PublicKey = new string('a', 64);
        });
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptionsMonitor<BotStreamingOptions>>().Get("discord")
            .EditInterval.Should().Be(TimeSpan.FromMilliseconds(1000));
    }

    [Fact]
    public async Task Approval_IsPostedWithAButtonPerChoice_AndAClickAnswersIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);
        var channel = await bot.Channels.OpenAsync(new DiscordConversation("g1", "c1", "t1").Key);

        var asked = BotTestRuntime.AskPermissionAsync(feature, channel);
        await discord.WaitForAsync(call => call.Method == "POST" && call.Path == $"{Api}/channels/t1/messages", "the request was posted");
        var posted = discord.CallsTo("POST", $"{Api}/channels/t1/messages").Single();
        Content(posted).Should().Contain("It deletes files.").And.NotContain("can't");
        var buttons = Buttons(posted);
        buttons.Should().Equal(BotControls.Choice("p1", 0), BotControls.Choice("p1", 1));
        buttons.Should().OnlyContain(id => id.Length <= 100);

        var response = await RespondAsync(bot, Click(buttons[1]));

        response.Should().Contain("\"type\":6");
        (await asked.WaitAsync(BotTestRuntime.Wait)).ChoiceId.Should().Be("deny");
        await discord.WaitForAsync(call => call.Method == "PATCH" && call.Path == $"{Api}/channels/t1/messages/p1" &&
                                           Content(call).Contains("Answered by u1.", StringComparison.Ordinal),
            "the request message shows who answered and loses its buttons");
        Buttons(discord.CallsTo("PATCH", $"{Api}/channels/t1/messages/p1").Last()).Should().BeEmpty();
    }

    [Fact]
    public async Task Approval_ClickedAfterItWasAnswered_TellsOnlyTheClicker()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);
        var channel = await bot.Channels.OpenAsync(new DiscordConversation("g1", "c1", "t1").Key);
        var asked = BotTestRuntime.AskPermissionAsync(feature, channel);
        await discord.WaitForAsync(call => call.Method == "POST" && call.Path == $"{Api}/channels/t1/messages", "the request was posted");

        await RespondAsync(bot, Click(BotControls.Choice("p1", 0), interactionId: "i1"));
        await asked.WaitAsync(BotTestRuntime.Wait);
        await RespondAsync(bot, Click(BotControls.Choice("p1", 1), interactionId: "i2"));

        var told = discord.CallsTo("POST", $"{Api}/webhooks/app1/tok-i2").Should().ContainSingle().Subject;
        Content(told).Should().Be("That is no longer waiting for an answer.");
        told.Json.GetProperty("flags").GetInt32().Should().Be(64);
    }

    [Fact]
    public async Task Question_AnswerButtonOpensAForm_WhoseSubmissionAnswersIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);
        var channel = await bot.Channels.OpenAsync(new DiscordConversation("g1", "c1", "t1").Key);
        AgentQuestion[] questions =
        [
            new("env", "Which environment?", Options: [new("staging", "Staging"), new("prod", "Production")]),
            new("why", "Why?")
        ];

        var asked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel), new UserQuestionRequestEvent("q1", "AskUser", questions));
        await discord.WaitForAsync(call => call.Method == "POST" && call.Path == $"{Api}/channels/t1/messages", "the request was posted");
        var answer = Buttons(discord.CallsTo("POST", $"{Api}/channels/t1/messages").Single()).First();
        answer.Should().Be(BotControls.Answer("q1"));

        var form = System.Text.Json.JsonDocument.Parse(await RespondAsync(bot, Click(answer))).RootElement;
        form.GetProperty("type").GetInt32().Should().Be(9);
        form.GetProperty("data").GetProperty("custom_id").GetString().Should().Be(answer);
        form.GetProperty("data").GetProperty("components").GetArrayLength().Should().Be(2);

        await RespondAsync(bot, $$"""
            {
              "id":"i10","application_id":"app1","type":5,"token":"tok-i10","version":1,
              "data":{"custom_id":"{{answer}}","components":[
                {"type":1,"components":[{"type":4,"custom_id":"0","value":"2"}]},
                {"type":1,"components":[{"type":4,"custom_id":"1","value":"release day"}]}
              ]},
              "guild_id":"g1","channel_id":"t1","channel":{"id":"t1","type":11,"parent_id":"c1"},
              "user":{"id":"u1","username":"ada","global_name":"Ada"}
            }
            """);

        var answered = await asked.WaitAsync(BotTestRuntime.Wait);
        answered.Outcome.Should().Be(QuestionOutcome.Answered);
        answered.Answers.Single(a => a.QuestionId == "env").SelectedOptionIds.Should().Equal("prod");
        answered.Answers.Single(a => a.QuestionId == "why").CustomText.Should().Be("release day");
    }

    [Fact]
    public async Task StopButtonOnThePlaceholder_StopsTheTurn_AndLeavesWithTheTurn()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);

        await SendAsync(bot, Mention("m1"));
        await discord.WaitForAsync(call => call.Method == "POST" && Content(call) == "...", "the placeholder was posted");
        var stop = Buttons(discord.Calls.First(call => call.Method == "POST" && Content(call) == "...")).Single();
        stop.Should().StartWith("hpd:s:");

        await RespondAsync(bot, Click(stop));

        await discord.WaitForAsync(call =>
            (call.Method == "POST" || call.Method == "PATCH") &&
            Content(call) == "(stopped)", "the turn ended stopped");
        Buttons(discord.CallsTo("PATCH", $"{Api}/channels/t1/messages/p1").Last()).Should().BeEmpty();
    }

    [Fact]
    public async Task StopCommand_StopsTheRunningTurn()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);

        await SendAsync(bot, Mention("m1"));
        await WaitForEditAsync(discord, $"{Api}/channels/t1/messages/p1", "Hel");
        var response = await RespondAsync(bot, StopCommand);

        response.Should().Contain("\"type\":5");
        await discord.WaitForAsync(call => call.Method == "POST" && Content(call) == "(stopped)", "the turn ended stopped");
        await WaitForEditAsync(discord, $"{Api}/webhooks/app1/tok5/messages/@original", "Stopped.");
        client.Calls.Should().Be(1, "/stop is not sent to the agent");
    }

    [Fact]
    public async Task StopCommand_BeforeAnyText_ShowsItInThePlaceholder()
    {
        var client = new ScriptedChatClient { HeldBeforeText = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);

        await SendAsync(bot, Mention("m1"));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await RespondAsync(bot, StopCommand);

        await WaitForEditAsync(discord, $"{Api}/channels/t1/messages/p1", "(stopped)");
        await WaitForEditAsync(discord, $"{Api}/webhooks/app1/tok5/messages/@original", "Stopped.");
        discord.Calls.Should().NotContain(call => call.Method == "POST" && Content(call) == "(stopped)");
        client.Calls.Should().Be(1, "/stop is not sent to the agent");
    }

    private const string StopCommand = """
        {
          "id":"i5","application_id":"app1","type":2,"token":"tok5","version":1,
          "data":{"name":"stop"},
          "guild_id":"g1","channel_id":"t1","channel":{"id":"t1","type":11,"parent_id":"c1"},
          "user":{"id":"u1","username":"ada","global_name":"Ada"}
        }
        """;

    [Fact]
    public async Task Attachments_AreDownloadedIntoTheInput_AndOneTooLargeIsNamed()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        const string url = "https://cdn.discordapp.com/attachments/1/2/notes.txt";
        discord.Files[url] = "hello"u8.ToArray();
        await using var bot = Bot(runtime, discord, config => config.MaxAttachmentBytes = 1024);

        await SendAsync(bot, Mention("m1", attachments: $$"""
            [{"id":"a1","filename":"notes.txt","url":"{{url}}","content_type":"text/plain","size":5},
             {"id":"a2","filename":"huge.bin","url":"https://cdn.discordapp.com/huge.bin","content_type":"application/octet-stream","size":999999}]
            """));
        await WaitForEditAsync(discord, $"{Api}/channels/t1/messages/p1", "Hello");

        var input = client.Requests.Single().Last(message => message.Role == ChatRole.User);
        var data = input.Contents.OfType<DataContent>().Should().ContainSingle().Subject;
        data.Name.Should().Be("notes.txt");
        data.MediaType.Should().Be("text/plain");
        data.Data.ToArray().Should().Equal("hello"u8.ToArray());
        input.Text.Should().Contain("[Attached but not read: huge.bin]");
        discord.Calls.Should().NotContain(call => call.Url.Contains("huge.bin", StringComparison.Ordinal), "a file over the limit is not downloaded");
    }

    [Fact]
    public async Task TopLevelMention_OpensAConversationOfItsOwn_NotAnAliasOfItsChannel()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);

        await SendAsync(bot, Mention("m1", channelId: "c1", channelType: 0));
        await SendAsync(bot, Mention("m2", channelId: "c1", channelType: 0));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls == 2, "both mentions are running");
        client.Release();
        foreach (var id in new[] { "m1", "m2" })
        {
            await discord.WaitForAsync(call => call.Path.StartsWith($"{Api}/channels/{id}/messages", StringComparison.Ordinal) &&
                                               Content(call).Contains("Hello", StringComparison.Ordinal), $"mention {id} is answered");
        }

        bot.Channels.TryGetOpen(new DiscordConversation("g1", "c1", "m1").Key, out _).Should().BeTrue();
        bot.Channels.TryGetOpen(new DiscordConversation("g1", "c1", "m2").Key, out _).Should().BeTrue();
        bot.Channels.TryGetOpen(new DiscordConversation("g1", "c1", "").Key, out _).Should().BeFalse();
        // The old thread ID codec round-trips the keys that broke it: a direct message and an empty thread.
        DiscordThreadId.Parse(DiscordThreadId.Format("@me", "d1")).Should().Be(new DiscordThreadId("@me", "d1", ""));
    }
}
