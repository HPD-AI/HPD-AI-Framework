using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// An audio file in a user message (not a call), handled as <see cref="VoiceConfig.Uploads"/> says: the model gets the
/// file, a transcript from the agent's speech-to-text client, or a note; or the run is refused.
/// </summary>
public sealed class UploadedAudioTests
{
    private static readonly byte[] Mp3 = [0xFF, 0xFB, 0x90, 0x64, 0x00, 0x01, 0x02, 0x03];

    [Fact]
    public async Task RouteByModel_AModelThatTakesAudio_GetsTheFile()
    {
        var (chat, stt) = await RunAsync(new VoiceUploadsConfig { ModelTakesAudio = true }, withSpeechToText: true);

        var audio = Assert.IsAssignableFrom<DataContent>(Assert.Single(UserContents(chat), IsAudio));
        Assert.Equal(Mp3, audio.Data.ToArray());
        Assert.Equal(0, stt!.Calls);
    }

    [Fact]
    public async Task RouteByModel_AModelThatDoesNotTakeAudio_GetsTheTranscript()
    {
        var (chat, stt) = await RunAsync(new VoiceUploadsConfig { ModelTakesAudio = false }, withSpeechToText: true);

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
    public async Task RouteByModel_TheModelCatalog_SaysWhetherTheModelTakesAudio()
    {
        var (withAudio, sttA) = await RunAsync(new VoiceUploadsConfig(), withSpeechToText: true, catalogModel: ("audio-model", "audio"));
        Assert.Contains(UserContents(withAudio), IsAudio);
        Assert.Equal(0, sttA!.Calls);

        var (textOnly, sttB) = await RunAsync(new VoiceUploadsConfig(), withSpeechToText: true, catalogModel: ("audio-model", "text"));
        Assert.DoesNotContain(UserContents(textOnly), IsAudio);
        Assert.Equal(1, sttB!.Calls);
    }

    [Fact]
    public async Task RouteByModel_AModelTheCatalogDoesNotList_GetsTheFile_WhenThereIsNoSpeechToText()
    {
        var (chat, _) = await RunAsync(new VoiceUploadsConfig(), withSpeechToText: false);

        Assert.Contains(UserContents(chat), IsAudio);
    }

    [Fact]
    public async Task TranscribeOnly_GivesTheTranscript_EvenToAModelThatTakesAudio()
    {
        var (chat, stt) = await RunAsync(
            new VoiceUploadsConfig { Handling = UploadedAudioHandling.TranscribeOnly, ModelTakesAudio = true },
            withSpeechToText: true);

        Assert.DoesNotContain(UserContents(chat), IsAudio);
        Assert.Contains(UserContents(chat).OfType<TextContent>(), text => text.Text.Contains("book a table"));
        Assert.Equal(1, stt!.Calls);
    }

    [Fact]
    public async Task ReferenceOnly_GivesANote_NotTheFileOrATranscript()
    {
        var (chat, stt) = await RunAsync(
            new VoiceUploadsConfig { Handling = UploadedAudioHandling.ReferenceOnly, ModelTakesAudio = true },
            withSpeechToText: true);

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
    public async Task ATextOnlyModel_WithNoSpeechToText_RefusesTheRunWithAClearError()
    {
        var chat = new FakeChatClient();
        var error = await RunExpectingErrorAsync(new VoiceUploadsConfig { ModelTakesAudio = false }, chat, withSpeechToText: false);

        Assert.Contains("no speech-to-text client", error);
        Assert.Empty(chat.CapturedRequests);
    }

    [Fact]
    public async Task TranscriptionNotAllowed_RefusesAFileTheModelDoesNotTake()
    {
        var chat = new FakeChatClient();
        var error = await RunExpectingErrorAsync(
            new VoiceUploadsConfig { ModelTakesAudio = false, AllowTranscription = false }, chat, withSpeechToText: true);

        Assert.Contains("AllowTranscription is false", error);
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
                    Voice = new VoiceRunConfig { Uploads = new VoiceUploadsConfig { ModelTakesAudio = true } }
                }
            });
        }
        finally
        {
            await agent.DisposeAsync();
        }

        Assert.Contains(UserContents(chat), IsAudio);
    }

    [Fact]
    public void Json_ReadsTheUploadsSection_AndRefusesAnUnknownHandling()
    {
        var voice = HpdAgentConfigSerializer.Deserialize(
            """{ "name": "a", "voice": { "uploads": { "handling": "transcribeOnly", "modelTakesAudio": false } } }""")!.Voice!;
        Assert.Equal(UploadedAudioHandling.TranscribeOnly, voice.Uploads.Handling);
        Assert.False(voice.Uploads.ModelTakesAudio);
        Assert.True(voice.Uploads.AllowTranscription);

        Assert.ThrowsAny<System.Text.Json.JsonException>(() => HpdAgentConfigSerializer.Deserialize(
            """{ "name": "a", "voice": { "uploads": { "handling": "routeByProviderCapability" } } }"""));
    }

    private static async Task<(FakeChatClient Chat, RecordingSpeechToText? Stt)> RunAsync(
        VoiceUploadsConfig uploads,
        bool withSpeechToText,
        (string Model, string Modality)? catalogModel = null)
    {
        var chat = new FakeChatClient();
        chat.EnqueueTextResponse("ok");
        var stt = withSpeechToText ? new RecordingSpeechToText() : null;
        var config = Config(uploads, stt);
        AgentRuntime agent;
        if (catalogModel is { } listed)
        {
            config.Clients.Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "anthropic" },
                ModelName = listed.Model,
                Override = ClientOverride<IChatClient>.Borrow(chat, "anthropic", "platform", "anthropic/chat")
            };
            agent = await new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .WithProviderModelCatalog(new OneModelCatalog("anthropic", new ProviderModelDescriptor(listed.Model)
                {
                    InputModalities = [listed.Modality]
                }))
                .AddAgent("uploads", config, isDefault: true)
                .BuildAsync();
        }
        else
        {
            agent = TestAgentFactory.Create(config, chat);
        }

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
            config.Clients.SpeechToText = new SpeechToTextClientConfig
            {
                Override = ClientOverride<ISpeechToTextClient>.Borrow(stt, "test", "local", "test/stt")
            };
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

    private sealed class OneModelCatalog(string providerKey, ProviderModelDescriptor model) : IProviderModelCatalog
    {
        public ValueTask<IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>>> GetModelsAsync(
            IReadOnlyList<string> providerKeys, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>>>(
                new Dictionary<string, IReadOnlyList<ProviderModelDescriptor>> { [providerKey] = [model] });
    }
}
