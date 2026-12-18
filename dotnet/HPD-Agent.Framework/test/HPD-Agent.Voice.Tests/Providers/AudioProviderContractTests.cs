using HPD.Agent.Providers;
using HPD.Agent.Providers.Audio.ElevenLabs;
using HPD.Agent.Providers.Audio.OpenAI;
using HPD.Agent.Providers.Audio.Silero;
using HPD.Agent.Providers.OpenAI;
using HPD.Agent.Secrets;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Voice.Tests.Providers;

/// <summary>
/// The audio providers' builders, generated composition, family factories and setup-time checks, through the public
/// client acquisition a call uses (<see cref="AgentRuntime.AcquireClientsAsync"/>). Ported from the deleted
/// HPD-Agent.Audio tests.
/// </summary>
public sealed class AudioProviderContractTests
{
    private const string AgentId = "audio-providers";

    [Fact]
    public void OpenAiBuilders_AuthorAtomicApiKeySelectionsForAllAudioFamilies()
    {
        var config = new AgentConfig()
            .WithOpenAISpeechToText("whisper-test")
            .WithOpenAITextToSpeech("tts-test")
            .WithOpenAIRealtime("realtime-test");

        AssertSelection(config.Clients.SpeechToText!, "openai", "openai:ApiKey");
        AssertSelection(config.Clients.TextToSpeech!, "openai", "openai:ApiKey");
        AssertSelection(config.Clients.Realtime!, "openai", "openai:ApiKey");
    }

    [Fact]
    public void ElevenLabsBuilders_AuthorAtomicApiKeySelectionsForBothFamilies()
    {
        var config = new AgentConfig()
            .WithElevenLabsSpeechToText("scribe-test")
            .WithElevenLabsTextToSpeech("eleven-test");

        AssertSelection(config.Clients.SpeechToText!, "elevenlabs", "elevenlabs:ApiKey");
        AssertSelection(config.Clients.TextToSpeech!, "elevenlabs", "elevenlabs:ApiKey");
    }

    [Fact]
    public void ConsumerGeneratedComposition_ContainsBothElevenLabsAudioFamilies()
    {
        var composition = Assert.IsType<ProviderComposition>(ProviderCompositionHost.Current);

        Assert.True(composition.Runtime.TryGetFactory(
            ElevenLabsAudioProvider.Key,
            "platform",
            ProviderClientFamily.SpeechToText,
            out var speechToText));
        Assert.NotNull(speechToText);
        Assert.True(composition.Runtime.TryGetFactory(
            ElevenLabsAudioProvider.Key,
            "platform",
            ProviderClientFamily.TextToSpeech,
            out var textToSpeech));
        Assert.NotNull(textToSpeech);
    }

    [Fact]
    public async Task GeneratedComposition_RoutesOpenAiChatAndAllAudioFamiliesThroughOneBackend()
    {
        var composition = Assert.IsType<ProviderComposition>(ProviderCompositionHost.Current);
        Assert.True(composition.Descriptors.TryGet("openai", out var descriptor));
        Assert.NotNull(descriptor);

        ProviderClientFamily[] expectedFamilies =
        [
            ProviderClientFamily.Chat,
            ProviderClientFamily.SpeechToText,
            ProviderClientFamily.TextToSpeech,
            ProviderClientFamily.Realtime
        ];
        Assert.All(expectedFamilies, family => Assert.Contains(family, descriptor.Families.Keys));

        var backend = descriptor.Backends["platform"];
        Assert.Equal("platform", backend.BackendKey);
        Assert.Contains(
            backend.Authentication,
            authentication => expectedFamilies.All(family => authentication.SupportedFamilies.Contains(family)));
        Assert.All(expectedFamilies, family =>
            Assert.NotNull(composition.Runtime.GetFactory("openai", "platform", family)));

        var config = new AgentConfig { Name = AgentId }
            .WithOpenAI("chat-test")
            .WithOpenAISpeechToText("stt-test")
            .WithOpenAITextToSpeech("tts-test")
            .WithOpenAIRealtime("realtime-test");
        await using var runtime = await BuildAsync(config);
        await using var clients = await runtime.AcquireClientsAsync(AgentId);

        Assert.NotNull(await clients.GetChatAsync());
        Assert.NotNull(await clients.GetSpeechToTextAsync());
        Assert.NotNull(await clients.GetTextToSpeechAsync());
        Assert.NotNull(await clients.GetRealtimeAsync());
        Assert.All(expectedFamilies, family =>
            Assert.Equal("openai", clients.GetExecutionIdentity(family)!.ProviderKey));
    }

    [Fact]
    public async Task ProviderTurnDetectionTuning_OutOfRange_IsRefusedWhenTheClientIsBuilt()
    {
        var openAi = new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()).WithOpenAISpeechToText(
            "gpt-transcribe", configure: options => options.ServerVadThreshold = 1.2);
        var elevenLabs = new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()).WithElevenLabsSpeechToText(
            "scribe-test", configureOptions: options => options.MinSilenceDurationMilliseconds = 0);
        var valid = new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()).WithElevenLabsSpeechToText(
            "scribe-test", configureOptions: options =>
            {
                options.VadSilenceThresholdSeconds = 0.5;
                options.VadThreshold = 0.4;
                options.MinSpeechDurationMilliseconds = 100;
                options.MinSilenceDurationMilliseconds = 100;
            });

        var openAiError = await Assert.ThrowsAsync<ClientSetupException>(() => SpeechToTextAsync(openAi));
        Assert.Contains("serverVadThreshold", openAiError.Message, StringComparison.Ordinal);
        var elevenLabsError = await Assert.ThrowsAsync<ClientSetupException>(() => SpeechToTextAsync(elevenLabs));
        Assert.Contains("minSilenceDurationMilliseconds", elevenLabsError.Message, StringComparison.Ordinal);
        Assert.NotNull(await SpeechToTextAsync(valid));
    }

    [Fact]
    public void AudioProviders_ExposeOnlyUniformAsyncFamilyFactories()
    {
        var openAi = new OpenAIAudioProvider();
        var elevenLabs = new ElevenLabsAudioProvider();
        var silero = new SileroAudioProvider();

        Assert.IsAssignableFrom<IProviderClientFactory<ISpeechToTextClient>>(openAi);
        Assert.IsAssignableFrom<IProviderClientFactory<ITextToSpeechClient>>(openAi);
        Assert.IsAssignableFrom<IProviderClientFactory<IRealtimeClient>>(openAi);
        Assert.IsAssignableFrom<IProviderClientFactory<ISpeechToTextClient>>(elevenLabs);
        Assert.IsAssignableFrom<IProviderClientFactory<ITextToSpeechClient>>(elevenLabs);
        Assert.IsAssignableFrom<IProviderClientFactory<global::HPD.Audio.VoiceActivity.IVoiceActivityDetector>>(silero);
        Assert.Equal(ProviderFamilyLifetime.StatefulPerAudioSession,
            silero.GetMetadata().Families[ProviderClientFamily.VoiceActivityDetection].Lifetime);
    }

    private static async Task<ISpeechToTextClient?> SpeechToTextAsync(AgentConfig config)
    {
        await using var runtime = await BuildAsync(config);
        await using var clients = await runtime.AcquireClientsAsync(AgentId);
        return await clients.GetSpeechToTextAsync();
    }

    private static async Task<AgentRuntime> BuildAsync(AgentConfig config) =>
        await new AgentRuntimeBuilder()
            .WithSecretResolver(new ExplicitSecretResolver(new Dictionary<string, string>
            {
                ["openai:ApiKey"] = "sk-test",
                ["elevenlabs:ApiKey"] = "el-test"
            }))
            .AddAgent(AgentId, config, isDefault: true)
            .BuildAsync();

    private static void AssertSelection(IProviderClientSettings config, string providerKey, string secretKey)
    {
        Assert.Equal(providerKey, config.Provider!.Key);
        Assert.Equal(secretKey,
            Assert.IsType<ApiKeyProviderAuthentication>(config.Provider.Authentication).SecretKey);
        Assert.Null(config.GetType().GetProperty("ApiKey"));
        Assert.Null(config.GetType().GetProperty("AuthenticationKey"));
    }
}
