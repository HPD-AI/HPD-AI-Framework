using Microsoft.Extensions.DependencyInjection;
using HPD.Agent.Audio.AgentIntegration;
using HPD.Agent.Providers;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Audio.LiveKit;

#pragma warning disable MEAI001

/// <summary>Methods that give an agent definition a managed LiveKit Audio session.</summary>
/// <remarks>
/// The LiveKit credential resolver and session authority configure one agent, so they live on its definition as
/// process-local Audio parts (<see cref="AudioConfig"/>); each agent built from the definition compiles its own
/// managed session backend from them.
/// </remarks>
public static class ManagedLiveKitAgentConfigExtensions
{
    /// <summary>
    /// Selects LiveKit as the agent's live Audio transport. The transport selection is definition data
    /// (<see cref="AudioConfig.Transport"/>); the credential resolver is a process-local part. Each agent built from
    /// the definition compiles a managed session with its configured speech-to-text and text-to-speech clients.
    /// Configure the speech-to-text provider first.
    /// </summary>
    public static AgentConfig WithLiveKitAudioTransport(
        this AgentConfig config,
        string endpoint,
        Func<ManagedAudioSessionStartRequest, CancellationToken, ValueTask<char[]>> credentialResolver,
        Action<AudioConfig>? configureAudio = null,
        LiveKitTransportProviderConfig? providerConfig = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        ArgumentNullException.ThrowIfNull(credentialResolver);

        var speechToText = config.ResolveClientConfig(ProviderClientFamily.SpeechToText)
            as SpeechToTextClientConfig
            ?? throw new InvalidOperationException(
                "Configure a speech-to-text provider before selecting the managed LiveKit transport.");
        if (string.IsNullOrWhiteSpace(speechToText.ModelName))
            throw new InvalidOperationException(
                "Managed LiveKit streaming transcription requires an explicit speech-to-text model.");

        providerConfig ??= new LiveKitTransportProviderConfig();
        var providerConfigElement = JsonSerializer.SerializeToElement(
            providerConfig,
            LiveKitManagedSessionJsonContext.Default.LiveKitTransportProviderConfig);
        var ownedProviderConfig = providerConfigElement.Deserialize(
            LiveKitManagedSessionJsonContext.Default.LiveKitTransportProviderConfig)
            ?? throw new InvalidOperationException("LiveKit transport configuration could not be snapshotted.");
        var audio = config.Audio ?? new AudioConfig();
        audio.Transport = new AudioTransportConfig
        {
            ComponentInstance = LiveKitAudioTransport.ComponentInstance,
            Endpoint = endpoint,
            Schema = "hpd.provider.livekit.audiotransport.config",
            Version = 1,
            ProviderConfig = providerConfigElement
        };
        config.Audio = audio;
        var parts = AudioRuntimeParts.For(config);
        if (parts.Composition is not null)
            throw new InvalidOperationException("An Audio runtime transport is already configured for this definition.");
        parts.Composition = new LiveKitRuntimeComposition(
            endpoint,
            credentialResolver,
            ownedProviderConfig,
            speechToText.ModelName,
            speechToText.SpeechLanguage,
            speechToText.SpeechSampleRate ?? 16_000,
            speechToText.Override?.Client);
        return configureAudio is null ? config : config.WithAudio(configureAudio);
    }

    /// <summary>Gives the agent a managed LiveKit Audio session authority without DI hosting.</summary>
    public static AgentConfig WithManagedLiveKitAudio(
        this AgentConfig config,
        LiveKitManagedAudioSessionBackendOptions options,
        Action<AudioRuntimeAttachmentOptions>? configureAudio = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);
        var authority = new ManagedAudioSessionAuthority(
            new LiveKitManagedAudioSessionBackend(options));
        var runtime = new AudioRuntimeAttachmentOptions
        {
            SessionControlAuthority = authority,
            EnableAssistantOutputPlayback = true
        };
        configureAudio?.Invoke(runtime);
        return config.WithAudioRuntimeAttachment(runtime);
    }

    /// <summary>Registers the same managed-session graph for ASP.NET Core/DI hosting.</summary>
    public static IServiceCollection AddManagedLiveKitAudio(
        this IServiceCollection services,
        LiveKitManagedAudioSessionBackendOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(options);
        services.AddSingleton<IManagedAudioSessionBackend, LiveKitManagedAudioSessionBackend>();
        services.AddSingleton<ManagedAudioSessionAuthority>();
        services.AddSingleton<IAudioSessionControlAuthority>(provider =>
            provider.GetRequiredService<ManagedAudioSessionAuthority>());
        return services;
    }

    private sealed class LiveKitRuntimeComposition(
        string endpoint,
        Func<ManagedAudioSessionStartRequest, CancellationToken, ValueTask<char[]>> credentialResolver,
        LiveKitTransportProviderConfig providerConfig,
        string speechModel,
        string? speechLanguage,
        int sampleRate,
        ISpeechToTextClient? borrowedSpeechToText) : IAudioRuntimeComposition
    {
        // Each agent built from the definition gets its own managed session backend.
        public AudioRuntimeAttachmentOptions Apply(
            AgentInstanceBuilder builder,
            AudioRuntimeAttachmentOptions options)
        {
            var transcriptSource = new ConfiguredManagedStreamingSpeechToTextSource(
                cancellationToken => AcquireSpeechToTextAsync(builder, borrowedSpeechToText, cancellationToken),
                new ManagedStreamingSpeechToTextOptions
                {
                    ModelId = speechModel,
                    LanguageCode = speechLanguage,
                    UseProviderVoiceActivityDetection = true
                });
            options.SessionControlAuthority = new ManagedAudioSessionAuthority(
                new LiveKitManagedAudioSessionBackend(new LiveKitManagedAudioSessionBackendOptions
                {
                    Endpoint = endpoint,
                    CredentialResolver = credentialResolver,
                    TranscriptSource = transcriptSource,
                    AudioSampleRateHz = sampleRate,
                    Transport = providerConfig
                }));
            options.EnableAssistantOutputPlayback = true;
            return options;
        }

        private static async ValueTask<ProviderClientConstruction<ISpeechToTextClient>> AcquireSpeechToTextAsync(
            AgentInstanceBuilder builder,
            ISpeechToTextClient? borrowedClient,
            CancellationToken cancellationToken)
        {
            var services = builder.ServiceProvider ?? throw new InvalidOperationException(
                "Build the Agent before opening a managed LiveKit Audio session.");
            ProviderClientConstruction<ISpeechToTextClient> construction;
            if (borrowedClient is not null)
            {
                construction = new ProviderClientConstruction<ISpeechToTextClient>
                {
                    Client = borrowedClient,
                    Owner = BorrowedClientOwner.Instance
                };
            }
            else
            {
                var composition = services.GetService<ProviderComposition>() ?? ProviderCompositionHost.Current
                    ?? throw new InvalidOperationException("The generated provider composition is unavailable.");
                var runtime = services.GetService<ProviderFamilyClientRuntime>() ??
                    new ProviderFamilyClientRuntime(composition, builder.ProviderRegistry, services);
                construction = await runtime.CreateAsync<ISpeechToTextClient>(
                    builder.Config,
                    ProviderClientFamily.SpeechToText,
                    source: ProviderSelectionSource.BuilderLocal,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            var client = construction.Client;
            var middleware = builder.Config.Clients.SpeechToText?.Middleware;
            if (middleware is not null)
                for (var index = middleware.Count - 1; index >= 0; index--)
                    client = middleware[index](client, services) ?? throw new InvalidOperationException(
                        "Speech-to-text client middleware returned null.");
            return construction with { Client = client };
        }

        private sealed class BorrowedClientOwner : IAsyncDisposable
        {
            internal static BorrowedClientOwner Instance { get; } = new();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
