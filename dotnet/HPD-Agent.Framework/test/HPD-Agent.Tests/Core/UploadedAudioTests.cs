using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// An audio file in a user message (not a call), handled as <see cref="VoiceConfig.Uploads"/> says: a chat model gets a
/// transcript from the agent's speech-to-text client by default, a note, or the file when the agent says the model
/// takes audio; or the run is refused.
/// </summary>
public sealed class UploadedAudioTests
{
    private static readonly byte[] Mp3 = [0xFF, 0xFB, 0x90, 0x64, 0x00, 0x01, 0x02, 0x03];

    [Fact]
    public async Task Transcribe_IsTheDefault_AndTheChatModelGetsTheTranscript_NeverTheFile()
    {
        var (chat, stt) = await RunAsync(new VoiceUploadsConfig(), withSpeechToText: true);

        var contents = UserContents(chat);
        Assert.DoesNotContain(contents, IsAudio);
        var transcript = Assert.Single(contents.OfType<TextContent>(), text => text.Text.Contains("book a table"));
        Assert.Contains("[Audio transcript of note.mp3]", transcript.Text);
        Assert.Equal("audio/mpeg", transcript.AdditionalProperties![AudioContent.TranscribedFromPropertyKey]);
        Assert.Contains(contents.OfType<TextContent>(), text => text.Text == "Listen to this.");
        Assert.Equal(1, stt!.Calls);
        Assert.Equal(Mp3, stt.LastAudio);
    }

    [Fact]
    public async Task AChatModel_WithNoSpeechToText_RefusesTheRunWithAClearError()
    {
        var chat = new FakeChatClient();
        var error = await RunExpectingErrorAsync(new VoiceUploadsConfig(), chat, withSpeechToText: false);

        Assert.Contains("no speech-to-text client", error);
        Assert.Empty(chat.CapturedRequests);
    }

    [Fact]
    public async Task SendToModel_GivesTheFileItself_AndNeedsNoSpeechToText()
    {
        var (chat, _) = await RunAsync(
            new VoiceUploadsConfig { Handling = UploadedAudioHandling.SendToModel }, withSpeechToText: false);

        var audio = Assert.IsAssignableFrom<DataContent>(Assert.Single(UserContents(chat), IsAudio));
        Assert.Equal(Mp3, audio.Data.ToArray());
    }

    [Fact]
    public async Task SendToModel_DoesNotTranscribe_EvenWithASpeechToTextClient()
    {
        var (chat, stt) = await RunAsync(
            new VoiceUploadsConfig { Handling = UploadedAudioHandling.SendToModel }, withSpeechToText: true);

        Assert.Contains(UserContents(chat), IsAudio);
        Assert.Equal(0, stt!.Calls);
    }

    [Fact]
    public async Task ReferenceOnly_GivesANote_NotTheFileOrATranscript()
    {
        var (chat, stt) = await RunAsync(
            new VoiceUploadsConfig { Handling = UploadedAudioHandling.ReferenceOnly }, withSpeechToText: true);

        var contents = UserContents(chat);
        Assert.DoesNotContain(contents, IsAudio);
        var note = Assert.Single(contents.OfType<TextContent>(), text => text.Text.StartsWith("[Audio file"));
        Assert.Contains("note.mp3", note.Text);
        Assert.Contains("audio/mpeg", note.Text);
        Assert.Equal(0, stt!.Calls);
    }

    [Fact]
    public async Task Reject_RefusesTheRun_BeforeTheModelIsCalled()
    {
        var chat = new FakeChatClient();
        var error = await RunExpectingErrorAsync(
            new VoiceUploadsConfig { Handling = UploadedAudioHandling.Reject }, chat, withSpeechToText: true);

        Assert.Contains("refuses audio files", error);
        Assert.Empty(chat.CapturedRequests);
    }

    [Fact]
    public async Task ARunOverride_ReplacesTheAgentsUploadSettings()
    {
        var chat = new FakeChatClient();
        chat.EnqueueTextResponse("ok");
        var stt = new RecordingSpeechToText();
        var config = Config(new VoiceUploadsConfig { Handling = UploadedAudioHandling.Reject }, stt);
        var agent = TestAgentFactory.Create(config, chat);
        try
        {
            await agent.RunAsync(new UserMessagesInputEvent
            {
                Messages = [Message()],
                RunConfig = new AgentRunConfig
                {
                    Voice = new VoiceConfigOverrides { Uploads = new VoiceUploadsConfigOverrides { Handling = UploadedAudioHandling.Transcribe } }
                }
            });
        }
        finally
        {
            await agent.DisposeAsync();
        }

        Assert.DoesNotContain(UserContents(chat), IsAudio);
        Assert.Equal(1, stt.Calls);
    }

    [Fact]
    public void Json_ReadsTheUploadsSection_AndRefusesTheRemovedSettings()
    {
        var voice = HpdAgentConfigSerializer.Deserialize(
            """{ "name": "a", "voice": { "uploads": { "handling": "referenceOnly" } } }""")!.Voice!;
        Assert.Equal(UploadedAudioHandling.ReferenceOnly, voice.Uploads.Handling);
        Assert.Equal(UploadedAudioHandling.SendToModel, HpdAgentConfigSerializer.Deserialize(
            """{ "name": "a", "voice": { "uploads": { "handling": "sendToModel" } } }""")!.Voice!.Uploads.Handling);

        Assert.ThrowsAny<System.Text.Json.JsonException>(() => HpdAgentConfigSerializer.Deserialize(
            """{ "name": "a", "voice": { "uploads": { "handling": "routeByModel" } } }"""));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => HpdAgentConfigSerializer.Deserialize(
            """{ "name": "a", "voice": { "uploads": { "handling": "transcribeOnly" } } }"""));
    }

    private static async Task<(FakeChatClient Chat, RecordingSpeechToText? Stt)> RunAsync(
        VoiceUploadsConfig uploads,
        bool withSpeechToText)
    {
        var chat = new FakeChatClient();
        chat.EnqueueTextResponse("ok");
        var stt = withSpeechToText ? new RecordingSpeechToText() : null;
        var agent = TestAgentFactory.Create(Config(uploads, stt), chat);
        try
        {
            await agent.RunAsync(new UserMessagesInputEvent { Messages = [Message()] });
        }
        finally
        {
            await agent.DisposeAsync();
        }
        return (chat, stt);
    }

    private static async Task<string> RunExpectingErrorAsync(VoiceUploadsConfig uploads, FakeChatClient chat, bool withSpeechToText)
    {
        chat.EnqueueTextResponse("ok");
        var agent = TestAgentFactory.Create(Config(uploads, withSpeechToText ? new RecordingSpeechToText() : null), chat);
        Exception exception;
        try
        {
            exception = await Assert.ThrowsAnyAsync<Exception>(async () =>
                await agent.RunAsync(new UserMessagesInputEvent { Messages = [Message()] }));
        }
        finally
        {
            await agent.DisposeAsync();
        }
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
            messages.Add(current.Message);
        return string.Join(" | ", messages);
    }

    private static AgentConfig Config(VoiceUploadsConfig uploads, ISpeechToTextClient? stt)
    {
        var config = new AgentConfig { Name = "uploads", Voice = new VoiceConfig { Uploads = uploads } };
        if (stt is not null)
            config = config with { Clients = config.Clients with { SpeechToText = new SpeechToTextClientConfig
            {
                Override = ClientOverride<ISpeechToTextClient>.Borrow(stt, "test", "local", "test/stt")
            } } };
        return config;
    }

    private static ChatMessage Message() =>
        new(ChatRole.User, [new TextContent("Listen to this."), new DataContent(Mp3, "audio/mpeg") { Name = "note.mp3" }])
        {
            MessageId = "uploaded"
        };

    private static IList<AIContent> UserContents(FakeChatClient chat) =>
        chat.CapturedRequests[0].Last(message => message.Role == ChatRole.User).Contents;

    private static bool IsAudio(AIContent content) => content switch
    {
        DataContent data => AudioContent.IsAudioMediaType(data.MediaType),
        UriContent uri => uri.HasTopLevelMediaType("audio"),
        _ => false
    };

    private sealed class RecordingSpeechToText : ISpeechToTextClient
    {
        public int Calls { get; private set; }

        public byte[]? LastAudio { get; private set; }

        public async Task<SpeechToTextResponse> GetTextAsync(
            Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            using var copy = new MemoryStream();
            await audioSpeechStream.CopyToAsync(copy, cancellationToken);
            LastAudio = copy.ToArray();
            return new SpeechToTextResponse("I'd like to book a table for two.");
        }

        public async IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(
            Stream audioSpeechStream,
            SpeechToTextOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
