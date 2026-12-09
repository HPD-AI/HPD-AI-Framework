using HPD.Agent.Audio.AgentIntegration.Output;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Audio.Tests;

#pragma warning disable MEAI001

/// <summary>
/// The attachment's assistant output speaks through the agent's text-to-speech client when the definition names a
/// provider for it, not only when it supplies a client object (D15).
/// </summary>
public sealed class AudioRuntimeProviderTextToSpeechTests
{
    [Fact]
    public async Task ProviderNamedTextToSpeech_ReachesAssistantOutput()
    {
        var speech = new RecordingTextToSpeechClient();
        var artifacts = new List<AssistantAudioOutputArtifactCapturedEvent>();
        var config = new AgentConfig()
            .WithChatClient(new FixedChatClient("spoken by a provider"))
            .WithAudioRuntimeAttachment(options =>
            {
                options.AssistantOutputSynthesisMode = AssistantOutputSynthesisMode.FinalText;
                options.AssistantOutputFormat = "mp3";
                options.PreparedOutputResolver = _ => PreparedOutputExecutionTestFixture.Create();
            });
        config.Clients.TextToSpeech = new TextToSpeechClientConfig
        {
            Provider = new ProviderReference { Key = "speech-test" },
            ModelName = "speech-model"
        };

        await using var runtime = await new AgentRuntimeBuilder(SpeechTestProvider.Composition(speech))
            .WithEventApplicationIdentity("HPD.Agent.Audio.Tests")
            .WithContentStore(new InMemoryContentStore())
            .AddAgent("HPD-Agent", config)
            .BuildAsync();
        using var subscription = runtime.Subscribe<AssistantAudioOutputArtifactCapturedEvent>(artifacts.Add);

        await runtime.CreateSessionAsync("provider-tts-session");
        var result = await runtime.RunAsync("Say it.", sessionId: "provider-tts-session");

        Assert.Equal("spoken by a provider", result.Text);
        Assert.Equal("spoken by a provider", speech.LastText);
        for (var attempt = 0; attempt < 50 && artifacts.Count == 0; attempt++)
            await Task.Delay(50);
        Assert.Single(artifacts);
    }

    private sealed class FixedChatClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, text)]) { ResponseId = "provider-tts" });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text) { ResponseId = "provider-tts" };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ProviderClientExecutionIdentity)
                ? PreparedOutputExecutionTestFixture.ChatClientIdentity
                : null;

        public void Dispose() { }
    }

    private sealed class RecordingTextToSpeechClient : ITextToSpeechClient
    {
        public string? LastText { get; private set; }

        public Task<TextToSpeechResponse> GetAudioAsync(
            string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastText = text;
            return Task.FromResult(new TextToSpeechResponse([new DataContent(new byte[] { 1, 2, 3 }, "audio/mpeg")])
            {
                ModelId = options?.ModelId
            });
        }

        public async IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(
            string text,
            TextToSpeechOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new TextToSpeechResponseUpdate((await GetAudioAsync(text, options, cancellationToken)).Contents)
            {
                Kind = TextToSpeechResponseUpdateKind.AudioUpdated
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(TextToSpeechClientMetadata)
                ? new TextToSpeechClientMetadata("speech-test", null, "speech-model")
                : null;

        public void Dispose() { }
    }

    /// <summary>A "speech-test" provider whose text-to-speech client is <paramref name="client"/>.</summary>
    private sealed class SpeechTestProvider(ITextToSpeechClient client) : IProvider, IProviderClientFactory<ITextToSpeechClient>
    {
        private static readonly IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families =
            new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
            {
                [ProviderClientFamily.TextToSpeech] = new() { Family = ProviderClientFamily.TextToSpeech }
            };

        public static ProviderComposition Composition(ITextToSpeechClient client) =>
            ProviderComposition.Create([
                new ProviderManifestFragment(
                    [new Descriptor()],
                    [new ProviderRuntimeFactoryRegistration(
                        "speech-test", ["local"], [ProviderClientFamily.TextToSpeech],
                        () => new SpeechTestProvider(client))],
                    [],
                    [])
            ]);

        public string ProviderKey => "speech-test";
        public string DisplayName => "Speech test";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
            ProviderClientCredentialBinding.ConstructionTime;

        public ValueTask<ProviderClientConstruction<ITextToSpeechClient>> CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderClientConstruction<ITextToSpeechClient>
            {
                Client = client,
                Owner = ProviderClientConstructionUtilities.Own()
            });

        public ProviderMetadata GetMetadata() => new()
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            Families = Families
        };

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
            ProviderValidationResult.Success();

        public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler() =>
            new HPD.Agent.ErrorHandling.GenericErrorHandler();

        private sealed class Descriptor : IProviderDescriptor
        {
            public string ProviderKey => "speech-test";
            public string DisplayName => "Speech test";
            public Uri? DocumentationUri => null;
            public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families =>
                SpeechTestProvider.Families;
            public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
                new Dictionary<string, ProviderBackendDescriptor>
                {
                    ["local"] = new()
                    {
                        BackendKey = "local",
                        IsDefault = true,
                        Families = SpeechTestProvider.Families,
                        Authentication =
                        [
                            new ProviderAuthenticationDescriptor
                            {
                                Kind = ProviderAuthenticationKind.Anonymous,
                                IsDefault = true,
                                SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.TextToSpeech }
                            }
                        ]
                    }
                };
            public IReadOnlyList<string> Aliases => [];
        }
    }
}
