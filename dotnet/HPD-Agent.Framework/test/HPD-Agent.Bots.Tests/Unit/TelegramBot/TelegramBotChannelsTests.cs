using System.Collections.Concurrent;
using System.Text;
using FluentAssertions;
using HPD.Agent.Bots.Telegram;
using HPD.Agent.Bots.Tests.TestInfrastructure;
using HPD.Agent.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Args;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Types.ReplyMarkups;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using ChatType = Telegram.Bot.Types.Enums.ChatType;
using TelegramBotAdapter = HPD.Agent.Bots.Telegram.TelegramBot;

namespace HPD.Agent.Bots.Tests.Unit.TelegramBot;

/// <summary>
/// The Telegram bot on runtime channels, end to end: updates in through the webhook, a real runtime with a scripted
/// model, and the Bot API answered in memory.
/// </summary>
public sealed class TelegramBotChannelsTests
{
    // A turn's placeholder, posted when it starts (escaped for MarkdownV2 or not).
    private static bool IsPlaceholder(SendMessageRequest send) => send.Text.Replace("\\", "") == "...";

    private static TelegramBotAdapter Bot(AgentRuntime runtime, FakeTelegram telegram, Action<TelegramBotConfig>? configure = null)
    {
        var config = new TelegramBotConfig
        {
            BotToken = "123456:TEST",
            UserName = "hpd_bot",
            Binding = new ChannelBinding.Agent(BotTestRuntime.AgentId),
        };
        configure?.Invoke(config);
        return new TelegramBotAdapter(Options.Create(config), TestHosts.For(runtime), telegram);
    }

    private static string Message(int messageId, string text = "hi", string extra = "") =>
        $$"""
        {
          "update_id": {{messageId}},
          "message": {
            "message_id": {{messageId}}, "date": 1700000000,
            "chat": { "id": 123, "type": "private", "first_name": "Ada" },
            "from": { "id": 7, "is_bot": false, "first_name": "Ada" },
            "{{(extra.Length == 0 ? "text" : "caption")}}": "{{text}}"{{extra}}
          }
        }
        """;

    private static async Task SendAsync(TelegramBotAdapter bot, string body)
    {
        var ctx = new DefaultHttpContext();
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Request.ContentLength = bytes.Length;
        ctx.Response.Body = new MemoryStream();
        ctx.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        await (await bot.HandleWebhookAsync(ctx)).ExecuteAsync(ctx);
        ctx.Response.StatusCode.Should().Be(200);
        await bot.Channels.WhenQueuedWorkDoneAsync();
    }

    // The placeholder (message 1000) shows the whole reply once the turn completes.
    private static Task WaitForReplyAsync(FakeTelegram telegram, string text) =>
        telegram.WaitUntilAsync(() => telegram.Requests.OfType<EditMessageTextRequest>()
            .Any(edit => edit.MessageId == 1000 && edit.Text.Contains(text, StringComparison.Ordinal)), $"the placeholder shows '{text}'");

    [Fact]
    public async Task RedeliveredUpdate_IsAdmittedOnce()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var telegram = new FakeTelegram();
        await using var bot = Bot(runtime, telegram);

        await SendAsync(bot, Message(42));
        await SendAsync(bot, Message(42));
        await WaitForReplyAsync(telegram, "Hello");

        client.Calls.Should().Be(1);
        telegram.Requests.OfType<SendMessageRequest>().Should().ContainSingle("only the placeholder is posted")
            .Which.Should().Match<SendMessageRequest>(send => IsPlaceholder(send));
        telegram.Requests.OfType<SetMessageReactionRequest>().Should().BeEmpty();
    }

    [Fact]
    public void Keys_AndInputIds_NameTheChatTopicAndMessage()
    {
        new TelegramConversation("123", "").Key.Should().Be(new ChannelKey("telegram", "123:"));
        TelegramConversation.TryParse(new ChannelKey("telegram", "-100:5")).Should().Be(new TelegramConversation("-100", "5"));
        TelegramInputId.ForMessage(123, 42).Should().Be("telegram:123:42");
        TelegramInputId.TryParse("telegram:123:42", out var chatId, out var messageId).Should().BeTrue();
        (chatId, messageId).Should().Be((123L, 42));
    }

    [Fact]
    public async Task MessageJoinedIntoTheRunningTurn_GetsAReaction_AndNoReplyOfItsOwn()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var telegram = new FakeTelegram();
        await using var bot = Bot(runtime, telegram);

        await SendAsync(bot, Message(42));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Message(43, "and this"));
        client.Release();
        await WaitForReplyAsync(telegram, "Hello");

        var reaction = telegram.Requests.OfType<SetMessageReactionRequest>().Should().ContainSingle().Subject;
        reaction.MessageId.Should().Be(43);
        telegram.Requests.OfType<SendMessageRequest>().Where(IsPlaceholder)
            .Should().ContainSingle("the joined message starts no turn of its own");
    }

    [Fact]
    public async Task MessageRefusedWhileBusy_IsToldSo()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var telegram = new FakeTelegram();
        await using var bot = Bot(runtime, telegram, config => config.WhenBusy = AgentBusyBehavior.Reject);

        await SendAsync(bot, Message(42));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Message(43));
        client.Release();

        await telegram.WaitUntilAsync(() => telegram.Requests.OfType<SendMessageRequest>()
            .Any(send => send.Text.Contains("still answering", StringComparison.Ordinal)), "the refusal was posted");
    }

    private static string Click(string data, int updateId = 900, int messageId = 1000) =>
        $$"""
        {
          "update_id": {{updateId}},
          "callback_query": {
            "id": "cb{{updateId}}", "chat_instance": "ci", "data": "{{data}}",
            "from": { "id": 7, "is_bot": false, "first_name": "Ada" },
            "message": { "message_id": {{messageId}}, "date": 1700000000, "chat": { "id": 123, "type": "private", "first_name": "Ada" }, "text": "x" }
          }
        }
        """;

    private static List<InlineKeyboardButton> Buttons(SendMessageRequest send) =>
        send.ReplyMarkup is InlineKeyboardMarkup keyboard ? [.. keyboard.InlineKeyboard.SelectMany(row => row)] : [];

    [Fact]
    public async Task Approval_IsPostedWithAButtonPerChoice_InCallbackDatasSixtyFourBytes_AndAClickAnswersIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var telegram = new FakeTelegram();
        await using var bot = Bot(runtime, telegram);
        var channel = await bot.Channels.OpenAsync(new TelegramConversation("123", "").Key);

        var asked = BotTestRuntime.AskPermissionAsync(feature, channel, id: new string('p', 200));
        await telegram.WaitUntilAsync(() => telegram.Requests.OfType<SendMessageRequest>().Any(), "the request was posted");
        var posted = telegram.Requests.OfType<SendMessageRequest>().Single();
        posted.Text.Should().Contain("It deletes files.").And.NotContain("can't");
        var buttons = Buttons(posted);
        buttons.Select(button => button.Text).Should().Equal("Allow", "Deny");
        buttons.Should().OnlyContain(button => Encoding.UTF8.GetByteCount(button.CallbackData!) <= 64, "a long request ID still fits");

        await SendAsync(bot, Click(buttons[0].CallbackData!));

        (await asked.WaitAsync(BotTestRuntime.Wait)).ChoiceId.Should().Be("allow");
        telegram.Requests.OfType<AnswerCallbackQueryRequest>().Single().Text.Should().BeNull();
        await telegram.WaitUntilAsync(() => telegram.Requests.OfType<EditMessageTextRequest>()
            .Any(edit => edit.MessageId == 1000 && edit.Text.Contains("Answered by 7.", StringComparison.Ordinal)), "the request shows who answered");
    }

    [Fact]
    public async Task Approval_ClickedAfterItWasAnswered_IsToldInTheClickersAlert()
    {
        var feature = new RequestFeature();
        await using var runtime = await BotTestRuntime.BuildAsync(new ScriptedChatClient(), feature);
        var telegram = new FakeTelegram();
        await using var bot = Bot(runtime, telegram);
        var channel = await bot.Channels.OpenAsync(new TelegramConversation("123", "").Key);
        var asked = BotTestRuntime.AskPermissionAsync(feature, channel);
        await telegram.WaitUntilAsync(() => telegram.Requests.OfType<SendMessageRequest>().Any(), "the request was posted");

        await SendAsync(bot, Click(BotControls.Choice("p1", 1), updateId: 901));
        (await asked.WaitAsync(BotTestRuntime.Wait)).ChoiceId.Should().Be("deny");
        await SendAsync(bot, Click(BotControls.Choice("p1", 0), updateId: 902));

        telegram.Requests.OfType<AnswerCallbackQueryRequest>().Last().Text.Should().Be("That is no longer waiting for an answer.");
    }

    [Fact]
    public async Task QuestionWithOptions_HasAButtonPerOption_AndOneWithout_IsAnsweredByTheNextMessage()
    {
        var feature = new RequestFeature();
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client, feature);
        var telegram = new FakeTelegram();
        await using var bot = Bot(runtime, telegram);
        var channel = await bot.Channels.OpenAsync(new TelegramConversation("123", "").Key);

        var picked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel),
            new UserQuestionRequestEvent("q1", "AskUser", [new("env", "Which environment?", Options: [new("staging", "Staging"), new("prod", "Production")])]));
        await telegram.WaitUntilAsync(() => telegram.Requests.OfType<SendMessageRequest>().Any(), "the question was posted");
        var options = Buttons(telegram.Requests.OfType<SendMessageRequest>().Single());
        options.Select(button => button.Text).Should().StartWith(["Staging", "Production"]);
        await SendAsync(bot, Click(options[1].CallbackData!));
        (await picked.WaitAsync(BotTestRuntime.Wait)).Answers.Single().SelectedOptionIds.Should().Equal("prod");

        var typed = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            BotTestRuntime.Main(channel), new UserQuestionRequestEvent("q2", "AskUser", [new("why", "Why?")]));
        await telegram.WaitUntilAsync(() => telegram.Requests.OfType<SendMessageRequest>()
            .Any(send => send.Text.Contains("Why?", StringComparison.Ordinal) && send.Text.Contains("Reply with your answer", StringComparison.Ordinal)),
            "the question says to reply");
        await SendAsync(bot, Message(42, "release day"));

        (await typed.WaitAsync(BotTestRuntime.Wait)).Answers.Single().CustomText.Should().Be("release day");
        client.Calls.Should().Be(0, "the answer is not sent to the agent");
    }

    [Fact]
    public async Task StopCommand_StopsTheRunningTurn_AndIsNotSentToTheAgent()
    {
        var client = new ScriptedChatClient { Held = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var telegram = new FakeTelegram();
        await using var bot = Bot(runtime, telegram);

        await SendAsync(bot, Message(42, "hi"));
        await WaitForReplyAsync(telegram, "Hel");
        await SendAsync(bot, Message(43, "/stop"));

        await telegram.WaitUntilAsync(() => telegram.Requests.OfType<SendMessageRequest>().Any(send => send.Text == "(stopped)"), "the turn ended stopped");
        client.Calls.Should().Be(1);
        telegram.Requests.OfType<SetMessageReactionRequest>().Should().BeEmpty("/stop is not a message to the agent");
    }

    [Fact]
    public async Task StopCommand_BeforeAnyText_ShowsItInThePlaceholder()
    {
        var client = new ScriptedChatClient { HeldBeforeText = true };
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var telegram = new FakeTelegram();
        await using var bot = Bot(runtime, telegram);

        await SendAsync(bot, Message(42, "hi"));
        await BotTestRuntime.WaitUntilAsync(() => client.Calls >= 1, "the turn called the model");
        await SendAsync(bot, Message(43, "/stop"));

        await WaitForReplyAsync(telegram, "(stopped)");
        telegram.Requests.OfType<SendMessageRequest>().Should().ContainSingle("only the placeholder is a message of its own");
        client.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Document_IsDownloadedIntoTheInput()
    {
        var client = new ScriptedChatClient();
        await using var runtime = await BotTestRuntime.BuildAsync(client);
        var telegram = new FakeTelegram();
        telegram.Files["doc1"] = "hello"u8.ToArray();
        await using var bot = Bot(runtime, telegram);

        await SendAsync(bot, Message(42, "read this", """
            , "document": { "file_id": "doc1", "file_unique_id": "u1", "file_name": "notes.txt", "mime_type": "text/plain", "file_size": 5 }
            """));
        await WaitForReplyAsync(telegram, "Hello");

        var input = client.Requests.Single().Last(message => message.Role == ChatRole.User);
        input.Text.Should().Contain("read this");
        var data = input.Contents.OfType<DataContent>().Should().ContainSingle().Subject;
        data.Name.Should().Be("notes.txt");
        data.Data.ToArray().Should().Equal("hello"u8.ToArray());
    }

    /// <summary>
    /// Answers the Bot API in memory and records every request: sent messages get IDs 1000, 1001, …; files in
    /// <see cref="Files"/> are served by file ID.
    /// </summary>
    private sealed class FakeTelegram : ITelegramBotClient
    {
        private readonly ConcurrentQueue<object> _requests = new();
        private int _nextMessageId = 999;

        public IReadOnlyList<object> Requests => [.. _requests];

        public ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public bool LocalBotServer => false;
        public long BotId => 123456;
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);
        public IExceptionParser ExceptionsParser { get; set; } = new DefaultExceptionParser();

        public event AsyncEventHandler<ApiRequestEventArgs>? OnMakingApiRequest;
        public event AsyncEventHandler<ApiResponseEventArgs>? OnApiResponseReceived;

        public async Task WaitUntilAsync(Func<bool> condition, string because)
        {
            try
            {
                await BotTestRuntime.WaitUntilAsync(condition, because);
            }
            catch (TimeoutException timeout)
            {
                var requests = string.Join("\n", Requests.Select(request => request switch
                {
                    SendMessageRequest send => $"send: {send.Text}",
                    EditMessageTextRequest edit => $"edit {edit.MessageId}: {edit.Text}",
                    _ => request.GetType().Name,
                }));
                throw new TimeoutException($"{timeout.Message} Requests:\n{requests}");
            }
        }

        public Task<TResponse> SendRequest<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            _ = OnMakingApiRequest;
            _ = OnApiResponseReceived;
            _requests.Enqueue(request);
            object response = request switch
            {
                SendMessageRequest send => Sent(send.ChatId, Interlocked.Increment(ref _nextMessageId), send.Text),
                EditMessageTextRequest edit => Sent(edit.ChatId, edit.MessageId, edit.Text),
                GetFileRequest file => new TGFile { FileId = file.FileId, FileUniqueId = file.FileId, FilePath = file.FileId },
                _ when typeof(TResponse) == typeof(bool) => true,
                _ => default(TResponse)!,
            };
            return Task.FromResult((TResponse)response);
        }

        public Task<bool> TestApi(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task DownloadFile(string filePath, Stream destination, CancellationToken cancellationToken = default) =>
            destination.WriteAsync(Files[filePath], cancellationToken).AsTask();

        public Task DownloadFile(TGFile file, Stream destination, CancellationToken cancellationToken = default) =>
            DownloadFile(file.FilePath!, destination, cancellationToken);

        private static Message Sent(ChatId chatId, int messageId, string text) => new()
        {
            Id = messageId,
            Date = DateTime.UtcNow,
            Chat = new Chat { Id = chatId.Identifier ?? 0, Type = ChatType.Private, FirstName = "Ada" },
            Text = text,
        };
    }
}
