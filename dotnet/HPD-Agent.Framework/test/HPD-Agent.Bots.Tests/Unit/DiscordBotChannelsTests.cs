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

    private static FakeHttpApi Discord() => new((call, n) => call switch
    {
        { Method: "GET" } when call.Path == $"{Api}/channels/t1" => """{"id":"t1","type":11,"name":"thread","parent_id":"c1"}""",
        { Method: "POST" } when ThreadPath().Match(call.Path) is { Success: true } thread => $$"""{"id":"{{thread.Groups[1].Value}}"}""",
        { Method: "POST" } when call.Path.EndsWith("/messages", StringComparison.Ordinal) => $$"""{"id":"p{{n}}"}""",
        { Method: "POST" } when call.Path.StartsWith($"{Api}/webhooks/", StringComparison.Ordinal) => $$"""{"id":"f{{n}}"}""",
        _ => null,
    });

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

    private static async Task SendAsync(DiscordBot bot, string json, string? gatewayEvent = "GATEWAY_MESSAGE_CREATE")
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
    }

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
        await WaitForEditAsync(discord, $"{Api}/channels/t1/messages/p2", "Hello");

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
        await WaitForEditAsync(discord, $"{Api}/channels/m1/messages/p2", "Hello");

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
        await WaitForEditAsync(discord, $"{Api}/channels/t1/messages/p2", "Hello");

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
    public async Task Request_IsPostedAsTextSayingItCannotBeAnsweredFromDiscord()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);
        var channel = await bot.Channels.OpenAsync(new DiscordConversation("g1", "c1", "t1").Key);

        _ = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel), new UserQuestionRequestEvent("q1", "AskUser", [new("env", "Which environment?")]));

        await discord.WaitForAsync(call => call.Method == "POST" && call.Path == $"{Api}/channels/t1/messages" &&
                                           Content(call).Contains("can't be given from Discord", StringComparison.Ordinal),
            "the request was posted as text");
        Content(discord.CallsTo("POST", $"{Api}/channels/t1/messages").Single()).Should().Contain("Which environment?");
    }

    [Fact]
    public async Task Attachments_AreLinkedInTheText()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var discord = Discord();
        await using var bot = Bot(runtime, discord);

        await SendAsync(bot, Mention("m1", attachments: """
            [{"id":"a1","filename":"notes.txt","url":"https://cdn.discordapp.com/notes.txt","content_type":"text/plain","size":5}]
            """));
        await WaitForEditAsync(discord, $"{Api}/channels/t1/messages/p2", "Hello");

        var input = client.Requests.Single().Last(message => message.Role == ChatRole.User);
        input.Text.Should().Contain("notes.txt: https://cdn.discordapp.com/notes.txt");
        input.Contents.OfType<DataContent>().Should().BeEmpty();
    }
}
