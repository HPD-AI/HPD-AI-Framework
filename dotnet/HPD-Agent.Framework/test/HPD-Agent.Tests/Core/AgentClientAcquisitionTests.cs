#pragma warning disable MEAI001
using System.Collections.Concurrent;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// <see cref="AgentRuntime.AcquireClientsAsync"/>: an agent's provider clients outside a run, resolved as its runs
/// resolve them (D15).
/// </summary>
public sealed class AgentClientAcquisitionTests
{
    [Fact]
    public async Task ProviderNamedSpeechClients_ResolveOutsideARun()
    {
        var provider = new VoiceTestProvider();
        await using var runtime = await BuildAsync(provider, Voice());

        await using var clients = await runtime.AcquireClientsAsync("voice");

        Assert.Same(provider.SpeechToText, await clients.GetSpeechToTextAsync());
        Assert.Same(provider.TextToSpeech, await clients.GetTextToSpeechAsync());
        Assert.Equal("voice-test", clients.GetExecutionIdentity(ProviderClientFamily.TextToSpeech)!.ProviderKey);
        Assert.Equal("tts-model", clients.GetResolvedConfig(ProviderClientFamily.TextToSpeech)!.ModelName);
        Assert.Null(await clients.GetRealtimeAsync());
    }

    [Fact]
    public async Task ClientObjects_ResolveOutsideARun()
    {
        var speechToText = new FakeSpeechToText();
        var config = Voice();
        config = config with { Clients = config.Clients with { SpeechToText = new SpeechToTextClientConfig
        {
            Override = ClientOverride<ISpeechToTextClient>.Borrow(speechToText, "custom", "local", "custom/stt")
        } } };
        await using var runtime = await BuildAsync(new VoiceTestProvider(), config);

        await using var clients = await runtime.AcquireClientsAsync("voice");

        Assert.Same(speechToText, await clients.GetSpeechToTextAsync());
        Assert.Equal("custom", clients.GetExecutionIdentity(ProviderClientFamily.SpeechToText)!.ProviderKey);
    }

    [Fact]
    public async Task AnOverrideWithNoIdentity_Resolves_AsTheHostsClient()
    {
        var speechToText = new FakeSpeechToText();
        var config = Voice();
        config = config with { Clients = config.Clients with { SpeechToText = new SpeechToTextClientConfig
        {
            Override = ClientOverride<ISpeechToTextClient>.Borrow(speechToText)
        } } };
        await using var runtime = await BuildAsync(new VoiceTestProvider(), config);

        await using var clients = await runtime.AcquireClientsAsync("voice");

        Assert.Same(speechToText, await clients.GetSpeechToTextAsync());
        var identity = clients.GetExecutionIdentity(ProviderClientFamily.SpeechToText)!;
        Assert.Equal("host", identity.ProviderKey);
        Assert.Equal("custom", identity.BackendKey);
        Assert.Equal("host/custom/SpeechToText", identity.OperationAdapterKey);
    }

    [Fact]
    public async Task AnOverrideWithOnlyAProvider_TakesTheRestFromItsConfiguration()
    {
        var provider = new VoiceTestProvider();
        var config = Voice();
        var agentClient = new FakeTextToSpeech();
        var owner = new CountingOwner();
        config = config with { Clients = config.Clients with { TextToSpeech = new TextToSpeechClientConfig
        {
            Provider = new ProviderReference { Key = "voice-test", Backend = "local" },
            ModelName = "tts-model",
            Override = ClientOverride<ITextToSpeechClient>.Transfer(agentClient, owner, RuntimeOverrideLifetime.Agent)
        } } };
        var run = new AgentRunConfig();
        run.Clients = run.Clients with { SpeechToText = SpeechToTextClientConfigOverrides.FromDefinition(new SpeechToTextClientConfig
        {
            Override = ClientOverride<ISpeechToTextClient>.Borrow(new FakeSpeechToText(), "mine")
        }) };
        await using var runtime = await BuildAsync(provider, config);

        await using var clients = await runtime.AcquireClientsAsync("voice", run);

        Assert.Same(agentClient, await clients.GetTextToSpeechAsync());
        var speech = clients.GetExecutionIdentity(ProviderClientFamily.TextToSpeech)!;
        Assert.Equal(("voice-test", "local", "voice-test/local/TextToSpeech", "tts-model"),
            (speech.ProviderKey, speech.BackendKey, speech.OperationAdapterKey, speech.ModelName));
        Assert.NotNull(await clients.GetSpeechToTextAsync());
        var heard = clients.GetExecutionIdentity(ProviderClientFamily.SpeechToText)!;
        Assert.Equal(("mine", "custom", "mine/custom/SpeechToText"), (heard.ProviderKey, heard.BackendKey, heard.OperationAdapterKey));
        Assert.Equal(0, provider.Constructions.GetValueOrDefault(ProviderClientFamily.TextToSpeech));
    }

    [Fact]
    public async Task AChatOverrideWithNoIdentity_IsAttributedToTheHost()
    {
        var config = new AgentConfig { Name = "voice" };
        config = config with { Clients = config.Clients with { Chat = new ChatClientConfig
        {
            Override = ClientOverride<IChatClient>.Borrow(new FakeChatClient())
        } } };
        await using var runtime = await BuildAsync(new VoiceTestProvider(), config);

        await using var clients = await runtime.AcquireClientsAsync("voice");

        Assert.NotNull(await clients.GetChatAsync());
        Assert.Equal("host", clients.GetExecutionIdentity(ProviderClientFamily.Chat)!.ProviderKey);
    }

    [Fact]
    public async Task RunSelection_ComesBeforeTheAgentsOwn_AndItsTransferredClientIsReleasedWithTheSet()
    {
        var provider = new VoiceTestProvider();
        await using var runtime = await BuildAsync(provider, Voice());
        var runClient = new FakeTextToSpeech();
        var owner = new CountingOwner();
        var run = new AgentRunConfig();
        run.Clients = run.Clients with { TextToSpeech = TextToSpeechClientConfigOverrides.FromDefinition(new TextToSpeechClientConfig
        {
            Override = ClientOverride<ITextToSpeechClient>.Transfer(
                runClient, owner, RuntimeOverrideLifetime.Run, "run", "local", "run/tts")
        }) };

        var clients = await runtime.AcquireClientsAsync("voice", run);
        Assert.Same(runClient, await clients.GetTextToSpeechAsync());
        Assert.Same(provider.SpeechToText, await clients.GetSpeechToTextAsync());
        Assert.Equal(0, owner.Disposals);

        await clients.DisposeAsync();

        Assert.Equal(1, owner.Disposals);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => clients.GetSpeechToTextAsync().AsTask());
    }

    [Fact]
    public async Task ReusableClients_ComeFromTheAgentsCache_AcrossSets()
    {
        var provider = new VoiceTestProvider();
        await using var runtime = await BuildAsync(provider, Voice());

        await using (var first = await runtime.AcquireClientsAsync("voice"))
            Assert.NotNull(await first.GetTextToSpeechAsync());
        await using (var second = await runtime.AcquireClientsAsync("voice"))
            Assert.NotNull(await second.GetTextToSpeechAsync());

        Assert.Equal(1, provider.Constructions[ProviderClientFamily.TextToSpeech]);
    }

    [Fact]
    public async Task UnknownAgent_IsRefused()
    {
        await using var runtime = await BuildAsync(new VoiceTestProvider(), Voice());

        var exception = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => runtime.AcquireClientsAsync("nobody").AsTask());

        Assert.Contains("'nobody'", exception.Message);
    }

    [Fact]
    public async Task GetChatAsync_ResolvesTheAgentsChat_AndASetWithNoOtherFamilyStillAnswersIt()
    {
        var provider = new VoiceTestProvider();
        var config = new AgentConfig { Name = "voice" };
        config = config with { Clients = config.Clients with { Chat = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "voice-test" },
            ModelName = "chat-model"
        } } };
        await using var runtime = await BuildAsync(provider, config);

        await using var clients = await runtime.AcquireClientsAsync("voice");

        var chat = await clients.GetChatAsync();
        Assert.NotNull(chat);
        Assert.Same(chat, await clients.GetChatAsync());
        Assert.Equal("voice-test", clients.GetExecutionIdentity(ProviderClientFamily.Chat)!.ProviderKey);
        Assert.Null(await clients.GetTextToSpeechAsync());
        Assert.Null(await clients.GetVoiceActivityAsync<TestVoiceActivity>());
    }

    [Fact]
    public async Task GetChatAsync_UsesTheRunsChatSelection()
    {
        var provider = new VoiceTestProvider();
        await using var runtime = await BuildAsync(provider, Voice());
        var runChat = new FakeChatClient();
        var run = new AgentRunConfig();
        run.Clients = run.Clients with { Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig
        {
            Override = ClientOverride<IChatClient>.Borrow(runChat, "run", "local", "run/chat")
        }) };

        await using var clients = await runtime.AcquireClientsAsync("voice", run);

        Assert.Same(runChat, await clients.GetChatAsync());
    }

    [Fact]
    public async Task VoiceActivityAndEndOfTurn_ResolveFromTheAgentsConfiguration()
    {
        var provider = new VoiceTestProvider();
        var config = Voice();
        config = config with { Clients = config.Clients with { VoiceActivity = new VoiceActivityClientConfig
        {
            Provider = new ProviderReference { Key = "voice-test" }
        } } };
        config = config with { Clients = config.Clients with { EndOfTurn = new EndOfTurnClientConfig
        {
            Provider = new ProviderReference { Key = "voice-test" }
        } } };
        await using var runtime = await BuildAsync(provider, config);

        TestVoiceActivity firstVoiceActivity;
        TestEndOfTurn firstEndOfTurn;
        await using (var first = await runtime.AcquireClientsAsync("voice"))
        {
            firstVoiceActivity = (await first.GetVoiceActivityAsync<TestVoiceActivity>())!;
            firstEndOfTurn = (await first.GetEndOfTurnAsync<TestEndOfTurn>())!;
            Assert.NotNull(firstVoiceActivity);
            Assert.NotNull(firstEndOfTurn);
            Assert.Equal(
                "voice-test",
                first.GetExecutionIdentity(ProviderClientFamily.VoiceActivityDetection)!.ProviderKey);
            Assert.False(firstVoiceActivity.Disposed);
        }
        // A per-session component is the set's own, released with it; a reusable one stays in the agent's cache.
        Assert.True(firstVoiceActivity.Disposed);
        Assert.False(firstEndOfTurn.Disposed);
        Assert.Equal(ProviderFamilyLifetime.StatefulPerAudioSession,
            provider.ObservedLifetimes[ProviderClientFamily.VoiceActivityDetection]);

        await using var second = await runtime.AcquireClientsAsync("voice");
        Assert.NotSame(firstVoiceActivity, await second.GetVoiceActivityAsync<TestVoiceActivity>());
        Assert.Same(firstEndOfTurn, await second.GetEndOfTurnAsync<TestEndOfTurn>());
    }

    [Fact]
    public async Task FeatureContext_AcquiresTheSameWay()
    {
        var provider = new VoiceTestProvider();
        var feature = new CapturingFeature();
        var builder = new AgentRuntimeBuilder(VoiceTestProvider.Composition(provider))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("voice", Voice());
        builder.GetOrAddFeature(() => feature);
        await using var runtime = await builder.BuildAsync();

        await using var clients = await feature.Context!.AcquireClientsAsync("voice");

        Assert.Same(provider.TextToSpeech, await clients.GetTextToSpeechAsync());
    }

    [Fact]
    public async Task AFailedResolve_IsNotKept_SoTheNextCallerTriesAgain()
    {
        var provider = new VoiceTestProvider();
        var failures = 1;
        provider.BeforeTextToSpeech = _ => Interlocked.Decrement(ref failures) >= 0
            ? Task.FromException(new InvalidOperationException("transient"))
            : Task.CompletedTask;
        await using var runtime = await BuildAsync(provider, Voice());
        await using var clients = await runtime.AcquireClientsAsync("voice");

        await Assert.ThrowsAsync<InvalidOperationException>(() => clients.GetTextToSpeechAsync().AsTask());

        Assert.Same(provider.TextToSpeech, await clients.GetTextToSpeechAsync());
    }

    [Fact]
    public async Task OneCallerCancelling_StopsOnlyItsOwnWait()
    {
        var provider = new VoiceTestProvider();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.BeforeTextToSpeech = cancellationToken => release.Task.WaitAsync(cancellationToken);
        await using var runtime = await BuildAsync(provider, Voice());
        await using var clients = await runtime.AcquireClientsAsync("voice");

        using var first = new CancellationTokenSource();
        var firstWait = clients.GetTextToSpeechAsync(first.Token).AsTask();
        var secondWait = clients.GetTextToSpeechAsync().AsTask();
        await first.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstWait);
        release.SetResult();

        Assert.Same(provider.TextToSpeech, await secondWait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(provider.TextToSpeech, await clients.GetTextToSpeechAsync());
        Assert.Equal(1, provider.Constructions[ProviderClientFamily.TextToSpeech]);
    }

    [Fact]
    public async Task TheAgentsTransferredClient_IsSharedByEverySet_AndReleasedWithTheRuntime()
    {
        var provider = new VoiceTestProvider();
        var config = Voice();
        var agentClient = new FakeTextToSpeech();
        var owner = new CountingOwner();
        config = config with { Clients = config.Clients with { TextToSpeech = new TextToSpeechClientConfig
        {
            Override = ClientOverride<ITextToSpeechClient>.Transfer(
                agentClient, owner, RuntimeOverrideLifetime.Agent, "custom", "local", "custom/tts")
        } } };
        var runtime = await BuildAsync(provider, config);

        await using (var first = await runtime.AcquireClientsAsync("voice"))
            Assert.Same(agentClient, await first.GetTextToSpeechAsync());
        await using (var second = await runtime.AcquireClientsAsync("voice"))
        {
            Assert.Same(agentClient, await second.GetTextToSpeechAsync());
            Assert.Equal("custom", second.GetExecutionIdentity(ProviderClientFamily.TextToSpeech)!.ProviderKey);
        }
        Assert.Equal(0, owner.Disposals);

        await runtime.DisposeAsync();

        Assert.Equal(1, owner.Disposals);
    }

    [Fact]
    public async Task DisposingTheRuntime_DoesNotWaitForASetALiveCallStillHolds()
    {
        var provider = new VoiceTestProvider();
        var runtime = await BuildAsync(provider, Voice());
        var held = await runtime.AcquireClientsAsync("voice");
        Assert.NotNull(await held.GetTextToSpeechAsync());

        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<ObjectDisposedException>(() => held.GetSpeechToTextAsync().AsTask());
        await held.DisposeAsync(); // the holder's own dispose afterwards is harmless
    }

    private static AgentConfig Voice()
    {
        var config = new AgentConfig { Name = "voice" };
        config = config with { Clients = config.Clients with { Chat = new ChatClientConfig { Provider = new ProviderReference { Key = "voice-test" } } } };
        config = config with { Clients = config.Clients with { SpeechToText = new SpeechToTextClientConfig
        {
            Provider = new ProviderReference { Key = "voice-test" },
            ModelName = "stt-model"
        } } };
        config = config with { Clients = config.Clients with { TextToSpeech = new TextToSpeechClientConfig
        {
            Provider = new ProviderReference { Key = "voice-test" },
            ModelName = "tts-model"
        } } };
        return config;
    }

    private static Task<AgentRuntime> BuildAsync(VoiceTestProvider provider, AgentConfig config) =>
        new AgentRuntimeBuilder(VoiceTestProvider.Composition(provider))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(config.Name!, config)
            .BuildAsync();

    private sealed class CapturingFeature : IAgentRuntimeFeature
    {
        public AgentRuntimeFeatureContext? Context { get; private set; }

        public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken)
        {
            Context = context;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingOwner : IAsyncDisposable
    {
        private int _disposals;
        public int Disposals => Volatile.Read(ref _disposals);
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class TestVoiceActivity : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class TestEndOfTurn : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A "voice-test" provider of chat, speech, voice-activity and end-of-turn clients.</summary>
    private sealed class VoiceTestProvider :
        IProvider,
        IProviderClientFactory<IChatClient>,
        IProviderClientFactory<ISpeechToTextClient>,
        IProviderClientFactory<ITextToSpeechClient>,
        IProviderClientFactory<TestVoiceActivity>,
        IProviderClientFactory<TestEndOfTurn>
    {
        private static readonly ProviderClientFamily[] AllFamilies =
        [
            ProviderClientFamily.Chat,
            ProviderClientFamily.SpeechToText,
            ProviderClientFamily.TextToSpeech,
            ProviderClientFamily.VoiceActivityDetection,
            ProviderClientFamily.EndOfTurnDetection
        ];

        public FakeChatClient Chat { get; } = new();
        public FakeSpeechToText SpeechToText { get; } = new();
        public FakeTextToSpeech TextToSpeech { get; } = new();
        public ConcurrentDictionary<ProviderClientFamily, int> Constructions { get; } = new();
        public ConcurrentDictionary<ProviderClientFamily, ProviderFamilyLifetime> ObservedLifetimes { get; } = new();

        public static ProviderComposition Composition(VoiceTestProvider provider) =>
            ProviderComposition.Create([
                new ProviderManifestFragment(
                    [new Descriptor()],
                    [new ProviderRuntimeFactoryRegistration("voice-test", ["local"], AllFamilies, () => provider)],
                    [],
                    [])
            ]);

        public string ProviderKey => "voice-test";
        public string DisplayName => "Voice test";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
            ProviderClientCredentialBinding.ConstructionTime;

        ValueTask<ProviderClientConstruction<IChatClient>> IProviderClientFactory<IChatClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
            Create<IChatClient>(context, Chat, null);

        ValueTask<ProviderClientConstruction<ISpeechToTextClient>> IProviderClientFactory<ISpeechToTextClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
            Create<ISpeechToTextClient>(context, SpeechToText, null);

        /// <summary>Runs before each text-to-speech construction: may wait or throw.</summary>
        public Func<CancellationToken, Task>? BeforeTextToSpeech { get; set; }

        async ValueTask<ProviderClientConstruction<ITextToSpeechClient>> IProviderClientFactory<ITextToSpeechClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken)
        {
            if (BeforeTextToSpeech is { } before)
                await before(cancellationToken);
            return await Create<ITextToSpeechClient>(context, TextToSpeech, null);
        }

        ValueTask<ProviderClientConstruction<TestVoiceActivity>> IProviderClientFactory<TestVoiceActivity>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken)
        {
            var component = new TestVoiceActivity();
            return Create(context, component, component);
        }

        ValueTask<ProviderClientConstruction<TestEndOfTurn>> IProviderClientFactory<TestEndOfTurn>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken)
        {
            var component = new TestEndOfTurn();
            return Create(context, component, component);
        }

        private ValueTask<ProviderClientConstruction<TClient>> Create<TClient>(
            ProviderClientConstructionContext context,
            TClient client,
            IAsyncDisposable? owner)
            where TClient : class
        {
            var family = context.EffectiveConfig.Family;
            Constructions.AddOrUpdate(family, 1, static (_, count) => count + 1);
            ObservedLifetimes[family] = context.Lifetime.Lifetime;
            return ValueTask.FromResult(new ProviderClientConstruction<TClient>
            {
                Client = client,
                Owner = owner ?? ProviderClientConstructionUtilities.Own()
            });
        }

        public ProviderMetadata GetMetadata() => new()
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            Families = Descriptor.FamilyDescriptors
        };

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
            ProviderValidationResult.Success();

        public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler() =>
            new HPD.Agent.ErrorHandling.GenericErrorHandler();

        private sealed class Descriptor : IProviderDescriptor
        {
            internal static readonly IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> FamilyDescriptors =
                AllFamilies.ToDictionary(family => family, family => new ProviderFamilyDescriptor
                {
                    Family = family,
                    Lifetime = family == ProviderClientFamily.VoiceActivityDetection
                        ? ProviderFamilyLifetime.StatefulPerAudioSession
                        : ProviderFamilyLifetime.ReusableClient
                });

            public string ProviderKey => "voice-test";
            public string DisplayName => "Voice test";
            public Uri? DocumentationUri => null;
            public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families => FamilyDescriptors;
            public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
                new Dictionary<string, ProviderBackendDescriptor>
                {
                    ["local"] = new()
                    {
                        BackendKey = "local",
                        IsDefault = true,
                        Families = FamilyDescriptors,
                        Authentication =
                        [
                            new ProviderAuthenticationDescriptor
                            {
                                Kind = ProviderAuthenticationKind.Anonymous,
                                IsDefault = true,
                                SupportedFamilies = AllFamilies.ToHashSet()
                            }
                        ]
                    }
                };
            public IReadOnlyList<string> Aliases => [];
        }
    }

    internal sealed class FakeTextToSpeech : ITextToSpeechClient
    {
        public Task<TextToSpeechResponse> GetAudioAsync(
            string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TextToSpeechResponse([new DataContent(new byte[] { 1 }, "audio/mpeg")]));

        public async IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(
            string text,
            TextToSpeechOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    internal sealed class FakeSpeechToText : ISpeechToTextClient
    {
        public Task<SpeechToTextResponse> GetTextAsync(
            Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SpeechToTextResponse("text"));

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
