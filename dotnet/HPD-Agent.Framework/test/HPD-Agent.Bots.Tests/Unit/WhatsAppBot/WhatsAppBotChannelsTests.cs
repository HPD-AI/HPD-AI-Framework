using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Bots.Tests.TestInfrastructure;
using HPD.Agent.Bots.WhatsApp;
using HPD.Agent.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HPD.Agent.Bots.Tests.Unit.WhatsAppBot;

/// <summary>
/// The WhatsApp bot on runtime channels, end to end: webhooks in, a real runtime with a scripted model, and the Cloud
/// API answered in memory.
/// </summary>
public sealed class WhatsAppBotChannelsTests
{
    private const string Messages = "/v25.0/phone123/messages";

    private static FakeHttpApi WhatsApp() => new((call, n) => call switch
    {
        { Method: "POST", Path: Messages } => $$"""{"messaging_product":"whatsapp","contacts":[],"messages":[{"id":"wamid.out{{n}}"}]}""",
        { Method: "GET" } when call.Path == "/v25.0/media-1" => """{"url":"https://media.example/m1","mime_type":"image/png","id":"media-1"}""",
        _ => """{"success":true}""",
    });

    private static HPD.Agent.Bots.WhatsApp.WhatsAppBot Bot(AgentRuntime runtime, FakeHttpApi whatsApp, Action<WhatsAppBotConfig>? configure = null)
    {
        var config = new WhatsAppBotConfig
        {
            AccessToken = "token",
            AppSecret = "secret",
            PhoneNumberId = "phone123",
            VerifyToken = "verify",
            Binding = new ChannelBinding.Agent(BotTestRuntime.AgentId),
        };
        configure?.Invoke(config);
        var options = Options.Create(config);
        return new HPD.Agent.Bots.WhatsApp.WhatsAppBot(options, TestHosts.For(runtime), new WhatsAppApiClient(whatsApp, options));
    }

    private static string Message(string wamid, string content = """ "type": "text", "text": { "body": "hi" } """) => $$"""
        {
          "object": "whatsapp_business_account",
          "entry": [{ "id": "waba", "changes": [{ "field": "messages", "value": {
            "messaging_product": "whatsapp",
            "metadata": { "display_phone_number": "15550000000", "phone_number_id": "phone123" },
            "contacts": [{ "profile": { "name": "Ada" }, "wa_id": "15551234567" }],
            "messages": [{ "from": "15551234567", "id": "{{wamid}}", "timestamp": "1700000000", {{content}} }]
          } }] }]
        }
        """;

    private static async Task SendAsync(HPD.Agent.Bots.WhatsApp.WhatsAppBot bot, string body)
    {
        var ctx = new DefaultHttpContext();
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Request.Method = "POST";
        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Request.ContentLength = bytes.Length;
        ctx.Response.Body = new MemoryStream();
        ctx.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        ctx.Request.Headers["x-hub-signature-256"] = "sha256=" + Convert.ToHexString(
            HMACSHA256.HashData("secret"u8.ToArray(), bytes)).ToLowerInvariant();
        await (await bot.HandleWebhookAsync(ctx)).ExecuteAsync(ctx);
        ctx.Response.StatusCode.Should().Be(200);
        await bot.Channels.WhenQueuedWorkDoneAsync();
    }

    private static IEnumerable<string> Texts(FakeHttpApi whatsApp) =>
        whatsApp.CallsTo("POST", Messages)
            .Where(call => call.Json.GetProperty("type").GetString() == "text")
            .Select(call => call.Json.GetProperty("text").GetProperty("body").GetString()!);

    private static Task WaitForTextAsync(FakeHttpApi whatsApp, string text) =>
        whatsApp.WaitUntilAsync(() => Texts(whatsApp).Any(body => body.Contains(text, StringComparison.Ordinal)), $"'{text}' was sent");

    [Fact]
    public async Task RedeliveredMessage_IsAdmittedOnce_AndTheReplyIsSentOnceComplete()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var whatsApp = WhatsApp();
        await using var bot = Bot(runtime, whatsApp);

        await SendAsync(bot, Message("wamid.1"));
        await SendAsync(bot, Message("wamid.1"));
        await WaitForTextAsync(whatsApp, "Hello");

        client.Calls.Should().Be(1);
        Texts(whatsApp).Should().Equal(["Hello"], "WhatsApp cannot edit a message, so the reply is sent once, complete");
        whatsApp.CallsTo("POST", Messages).Should().NotContain(call => call.Json.GetProperty("type").GetString() == "reaction");
    }

    [Fact]
    public void Keys_AndInputIds_NameThePhoneNumberUserAndMessage()
    {
        new WhatsAppConversation("phone123", "15551234567").Key.Should().Be(new ChannelKey("whatsapp", "phone123:15551234567"));
        WhatsAppInputId.ForMessage("wamid.1").Should().Be("whatsapp:wamid.1");
        WhatsAppInputId.TryParse("whatsapp:wamid.1", out var wamid).Should().BeTrue();
        wamid.Should().Be("wamid.1");
    }

    [Fact]
    public void Registration_ShowsNothingUntilTheReplyCompletes()
    {
        var services = new ServiceCollection();
        services.AddWhatsappBot(config =>
        {
            config.AccessToken = "token";
            config.AppSecret = "secret";
            config.PhoneNumberId = "phone123";
            config.VerifyToken = "verify";
        });
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptionsMonitor<BotStreamingOptions>>().Get("whatsapp").EditInterval.Should().BeNull();
    }

    [Fact]
    public async Task MessageJoinedIntoTheRunningTurn_GetsAReaction_AndNoReplyOfItsOwn()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var whatsApp = WhatsApp();
        await using var bot = Bot(runtime, whatsApp);

        await SendAsync(bot, Message("wamid.1"));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Message("wamid.2"));
        client.Release();
        await WaitForTextAsync(whatsApp, "Hello");

        var reaction = whatsApp.CallsTo("POST", Messages).Single(call => call.Json.GetProperty("type").GetString() == "reaction").Json;
        reaction.GetProperty("reaction").GetProperty("message_id").GetString().Should().Be("wamid.2");
    }

    [Fact]
    public async Task MessageRefusedWhileBusy_IsToldSo()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var whatsApp = WhatsApp();
        await using var bot = Bot(runtime, whatsApp, config => config.WhenBusy = AgentBusyBehavior.Reject);

        await SendAsync(bot, Message("wamid.1"));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Message("wamid.2"));
        client.Release();

        await WaitForTextAsync(whatsApp, "still answering");
    }

    private static string Reply(string wamid, string kind, string id, string title = "x") =>
        Message(wamid, $$"""
            "type": "interactive", "interactive": { "type": "{{kind}}", "{{kind}}": { "id": "{{id}}", "title": "{{title}}" } }
            """);

    private static IEnumerable<System.Text.Json.JsonElement> Interactives(FakeHttpApi whatsApp) =>
        whatsApp.CallsTo("POST", Messages)
            .Where(call => call.Json.GetProperty("type").GetString() == "interactive")
            .Select(call => call.Json.GetProperty("interactive"));

    [Fact]
    public async Task Approval_IsSentWithAReplyButtonPerChoice_AndATapAnswersIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var whatsApp = WhatsApp();
        await using var bot = Bot(runtime, whatsApp);
        var channel = await bot.Channels.OpenAsync(new WhatsAppConversation("phone123", "15551234567").Key);

        var asked = BotTestRuntime.AskPermissionAsync(feature, channel);
        await whatsApp.WaitUntilAsync(() => Interactives(whatsApp).Any(), "the request was sent");
        var message = Interactives(whatsApp).Single();
        message.GetProperty("type").GetString().Should().Be("button");
        message.GetProperty("body").GetProperty("text").GetString().Should().Contain("It deletes files.");
        var buttons = message.GetProperty("action").GetProperty("buttons").EnumerateArray()
            .Select(button => button.GetProperty("reply")).ToList();
        buttons.Select(button => button.GetProperty("title").GetString()).Should().Equal("Allow", "Deny");

        await SendAsync(bot, Reply("wamid.tap", "button_reply", buttons[0].GetProperty("id").GetString()!));

        (await asked.WaitAsync(BotTestRuntime.Wait)).ChoiceId.Should().Be("allow");
    }

    [Fact]
    public async Task QuestionWithMoreThanThreeOptions_IsAListMessage_WhoseRowAnswersIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var whatsApp = WhatsApp();
        await using var bot = Bot(runtime, whatsApp);
        var channel = await bot.Channels.OpenAsync(new WhatsAppConversation("phone123", "15551234567").Key);

        var asked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel),
            new UserQuestionRequestEvent("q1", "AskUser",
                [new("env", "Which environment?", Options: [new("dev", "Dev"), new("qa", "QA"), new("staging", "Staging"), new("prod", "Production")])]));
        await whatsApp.WaitUntilAsync(() => Interactives(whatsApp).Any(), "the question was sent");
        var message = Interactives(whatsApp).Single();
        message.GetProperty("type").GetString().Should().Be("list");
        var rows = message.GetProperty("action").GetProperty("sections")[0].GetProperty("rows").EnumerateArray().ToList();
        rows.Select(row => row.GetProperty("title").GetString()).Should().StartWith(["Dev", "QA", "Staging", "Production"]);

        await SendAsync(bot, Reply("wamid.row", "list_reply", rows[3].GetProperty("id").GetString()!));

        (await asked.WaitAsync(BotTestRuntime.Wait)).Answers.Single().SelectedOptionIds.Should().Equal("prod");
    }

    [Fact]
    public async Task OpenQuestion_IsAnsweredByTheNextMessage_AndATapAfterwardsIsToldItWasAnswered()
    {
        var feature = new RequestFeature();
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client, feature);
        var whatsApp = WhatsApp();
        await using var bot = Bot(runtime, whatsApp);
        var channel = await bot.Channels.OpenAsync(new WhatsAppConversation("phone123", "15551234567").Key);

        var asked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel), new UserQuestionRequestEvent("q1", "AskUser", [new("why", "Why?")]));
        await whatsApp.WaitUntilAsync(() => Interactives(whatsApp).Any(message =>
            message.GetProperty("body").GetProperty("text").GetString()!.Contains("Reply with your answer", StringComparison.Ordinal)), "the question says to reply");
        await SendAsync(bot, Message("wamid.2", """ "type": "text", "text": { "body": "release day" } """));

        (await asked.WaitAsync(BotTestRuntime.Wait)).Answers.Single().CustomText.Should().Be("release day");
        client.Calls.Should().Be(0, "the answer is not sent to the agent");

        await SendAsync(bot, Reply("wamid.late", "button_reply", BotControls.Choice("q1", 0)));
        await WaitForTextAsync(whatsApp, "That is no longer waiting for an answer.");
    }

    [Fact]
    public async Task Stop_StopsTheRunningTurn_AndIsNotSentToTheAgent()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var whatsApp = WhatsApp();
        await using var bot = Bot(runtime, whatsApp);

        await SendAsync(bot, Message("wamid.1"));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Message("wamid.2", """ "type": "text", "text": { "body": "Stop" } """));

        await WaitForTextAsync(whatsApp, "(stopped)");
        client.Calls.Should().Be(1);
        whatsApp.CallsTo("POST", Messages).Should().NotContain(call => call.Json.GetProperty("type").GetString() == "reaction");
    }

    [Fact]
    public async Task Media_IsDownloadedIntoTheInput()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var whatsApp = WhatsApp();
        whatsApp.Files["https://media.example/m1"] = [1, 2, 3];
        await using var bot = Bot(runtime, whatsApp);

        await SendAsync(bot, Message("wamid.1", """ "type": "image", "image": { "id": "media-1", "mime_type": "image/png", "caption": "look" } """));
        await WaitForTextAsync(whatsApp, "Hello");

        var input = client.Requests.Single().Last(message => message.Role == ChatRole.User);
        input.Text.Should().Contain("look");
        input.Contents.OfType<DataContent>().Should().ContainSingle().Which.Data.ToArray().Should().Equal(1, 2, 3);
    }
}
