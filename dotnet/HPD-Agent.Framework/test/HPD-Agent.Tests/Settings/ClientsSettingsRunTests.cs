using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.AgentConfigSettings;

/// <summary>
/// The provider client families as one settings type each, used as the agent definition and as a run: which members a run may set, how a run
/// layers over the definition member by member, where a provider change starts a family fresh, what a reset undoes, and what is kept off the wire.
/// </summary>
public class ClientsSettingsRunTests
{
    private static List<string> R(params string[] items) => [.. items];
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);

    private static ProviderReference Provider(string key, string? secret = null) => new()
    {
        Key = key,
        Backend = "platform",
        Authentication = new ApiKeyProviderAuthentication { SecretKey = secret ?? $"{key}:ApiKey" }
    };

    private static AgentConfig Agent() => new()
    {
        Name = "agent",
        Clients = new ClientsSettings
        {
            Transport = AgentModelTransportMode.Chat,
            Chat = new ChatClientSettings
            {
                Provider = Provider("openai"),
                ModelName = "gpt-agent",
                Endpoint = "https://agent.example/v1",
                Temperature = 0.5,
                TopP = 0.9,
                MaxOutputTokens = 512,
                StopSequences = ["END"],
                Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium }
            },
            Embeddings = new EmbeddingsClientSettings { Provider = Provider("openai"), ModelName = "embed-agent", Dimensions = 256 },
            TextToSpeech = new TextToSpeechClientSettings { Provider = Provider("elevenlabs"), ModelName = "tts-agent", VoiceId = "voice-agent", Speed = 1.25f }
        }
    };

    private static AgentRunConfig Run(string clientsJson) =>
        HpdAgentConfigSerializer.DeserializeRunConfig($$"""{ "clients": {{clientsJson}} }""")!;

    private static ClientsSettings Resolve(AgentConfig agent, AgentRunConfig? run) => RunSections.Clients.Resolve(agent.Clients, run);

    // --- shape ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Section_IsClients_AndEveryFamilyIsANestedGroup()
    {
        Assert.Equal("clients", ClientsSettings.Section);
        var transport = ClientsSettings.Members.Single(static member => member.Name == "transport");
        Assert.True(transport.RunSettable);
        Assert.Equal(Combine.Replace, transport.Combine);
        var groups = ClientsSettings.Members.Where(static member => member.IsGroup).Select(static member => member.Name).ToArray();
        Assert.Equal(
            new[] { "chat", "textToSpeech", "speechToText", "realtime", "imageGeneration", "embeddings", "hostedFiles", "voiceActivity", "endOfTurn", "decision", "modelCatalog" },
            groups);
    }

    [Fact]
    public void ChatMembers_AreRunSettable_WithReplace_AndMiddlewareIsDefinitionOnlyAndOffTheWire()
    {
        var wire = ChatClientSettings.Members.Where(static member => member.OnWire).ToArray();
        Assert.All(wire, static member => Assert.True(member.RunSettable, member.Name));
        Assert.All(wire, static member => Assert.Equal(Combine.Replace, member.Combine));
        Assert.Equal(
            new[]
            {
                "provider", "modelName", "endpoint", "customHeaders", "temperature", "topP", "topK", "maxOutputTokens",
                "frequencyPenalty", "presencePenalty", "seed", "stopSequences", "reasoning"
            },
            wire.Select(static member => member.Name).ToArray());

        // The live objects, the provider payloads the serializer binds out of band, and the definition-only wrappers are not on the wire.
        Assert.DoesNotContain(wire, static member => member.PropertyName is "Override" or "Middleware" or "ConfigureOptions" or "ProviderConfig" or "ProviderOptions");
        Assert.Contains(ChatClientSettings.Members, static member => member.PropertyName == "Middleware" && !member.OnWire && !member.RunSettable);
    }

    [Fact]
    public void Schema_ListsOnlyTheWireMembers()
    {
        var properties = Settings.JsonSchema<ChatClientSettings>()["properties"]!.AsObject().Select(static pair => pair.Key).ToArray();
        Assert.Contains("temperature", properties);
        Assert.Contains("provider", properties);
        Assert.DoesNotContain("override", properties);
        Assert.DoesNotContain("middleware", properties);
        Assert.DoesNotContain("providerConfig", properties);
        Assert.DoesNotContain("providerOptions", properties);
    }

    [Fact]
    public void Defaults_HaveNothingSet_AndKeepTheFormerEmptyValues()
    {
        var chat = new ChatClientSettings();
        Assert.False(Settings.AnySet(chat));
        Assert.Null(chat.Provider);
        Assert.Null(chat.Temperature);
        Assert.True(chat.StopSequences.IsEmpty);
        Assert.True(chat.Middleware.IsEmpty);
        Assert.Null(chat.Override);
        Assert.False(Settings.AnySet(new ClientsSettings().Embeddings));
        Assert.Null(new ClientsSettings().GetFamilyConfig(ProviderClientFamily.Chat));
    }

    // --- a run over the definition -------------------------------------------------------------------------------------------------

    [Fact]
    public void Run_ChangingOneChatMember_KeepsEveryOtherMemberOfTheAgentsChat()
    {
        var agent = Agent();

        var effective = Resolve(agent, Run("""{ "chat": { "temperature": 0.1 } }"""));

        Assert.Equal(0.1, effective.Chat.Temperature);
        Assert.Equal("gpt-agent", effective.Chat.ModelName);
        Assert.Equal("openai", effective.Chat.Provider!.Key);
        Assert.Equal("https://agent.example/v1", effective.Chat.Endpoint);
        Assert.Equal(0.9, effective.Chat.TopP);
        Assert.Equal(512, effective.Chat.MaxOutputTokens);
        Assert.Equal(new[] { "END" }, effective.Chat.StopSequences);
        Assert.Equal(ReasoningEffort.Medium, effective.Chat.Reasoning!.Effort);
        // The other families and the transport are the agent's.
        Assert.Equal("embed-agent", effective.Embeddings.ModelName);
        Assert.Equal(256, effective.Embeddings.Dimensions);
        Assert.Equal("voice-agent", effective.TextToSpeech.VoiceId);
        Assert.Equal(AgentModelTransportMode.Chat, effective.Transport);
    }

    [Fact]
    public void Run_ListsAndWholeValues_ReplaceWhatTheAgentSet()
    {
        var effective = Resolve(Agent(), Run("""{ "chat": { "stopSequences": ["A", "B"], "reasoning": { "effort": "high" } } }"""));

        Assert.Equal(new[] { "A", "B" }, effective.Chat.StopSequences);
        Assert.Equal(ReasoningEffort.High, effective.Chat.Reasoning!.Effort);
        Assert.Equal(0.5, effective.Chat.Temperature);
    }

    [Fact]
    public void Run_ModelChange_KeepsTheAgentsProviderAndCredentials()
    {
        var effective = Resolve(Agent(), Run("""{ "chat": { "modelName": "gpt-run" } }"""));

        Assert.Equal("gpt-run", effective.Chat.ModelName);
        Assert.Equal("openai", effective.Chat.Provider!.Key);
        Assert.Equal("openai:ApiKey", Assert.IsType<ApiKeyProviderAuthentication>(effective.Chat.Provider.Authentication).SecretKey);
        Assert.Equal(0.5, effective.Chat.Temperature);
    }

    [Fact]
    public void Run_NamingAProvider_StartsTheFamilyFresh()
    {
        var effective = Resolve(Agent(), Run("""{ "chat": { "provider": { "key": "anthropic", "backend": "platform", "authentication": { "type": "api-key", "secretKey": "anthropic:ApiKey" } }, "modelName": "claude-run" } }"""));

        Assert.Equal("anthropic", effective.Chat.Provider!.Key);
        Assert.Equal("claude-run", effective.Chat.ModelName);
        // Nothing of the agent's chat is carried to the new provider.
        Assert.Null(effective.Chat.Endpoint);
        Assert.Null(effective.Chat.Temperature);
        Assert.Null(effective.Chat.TopP);
        Assert.Null(effective.Chat.MaxOutputTokens);
        Assert.True(effective.Chat.StopSequences.IsEmpty);
        Assert.Null(effective.Chat.Reasoning);
        // Another family is untouched.
        Assert.Equal("embed-agent", effective.Embeddings.ModelName);
    }

    [Fact]
    public void Run_ARunOnlyTouchesTheFamiliesItNames()
    {
        var effective = Resolve(Agent(), Run("""{ "embeddings": { "dimensions": 64 }, "transport": "realtime" }"""));

        Assert.Equal(64, effective.Embeddings.Dimensions);
        Assert.Equal("embed-agent", effective.Embeddings.ModelName);
        Assert.Equal(AgentModelTransportMode.Realtime, effective.Transport);
        Assert.Equal(Agent().Clients.Chat, effective.Chat);
    }

    [Fact]
    public void Run_WithNoClients_ReturnsTheAgentsSettings()
    {
        var agent = Agent();
        Assert.Same(agent.Clients, Resolve(agent, null));
        Assert.Equal(agent.Clients, Resolve(agent, new AgentRunConfig()));
        Assert.Equal(new ClientsSettings(), Resolve(new AgentConfig(), null));
    }

    // --- code-supplied client objects ---------------------------------------------------------------------------------------------

    [Fact]
    public void ChatOverride_InARun_DoesNotStartTheFamilyFresh_ButAnotherFamilysOverrideDoes()
    {
        var chatClient = ClientOverride<IChatClient>.Borrow(new NullChat(), "test", "local", "test.chat");
        var run = new AgentRunConfig { Clients = new ClientsSettings { Chat = new ChatClientSettings { Override = chatClient } } };
        var chat = Resolve(Agent(), run).Chat;
        Assert.Same(chatClient, chat.Override);
        Assert.Equal("gpt-agent", chat.ModelName);
        Assert.Equal(0.5, chat.Temperature);

        // For every other family the run's client object chooses the client, so the family starts fresh.
        var embedding = ClientOverride<IEmbeddingGenerator>.Borrow(new NullEmbedding(), "test", "local", "test.embed");
        var embeddingRun = new AgentRunConfig { Clients = new ClientsSettings { Embeddings = new EmbeddingsClientSettings { Override = embedding } } };
        var embeddings = Resolve(Agent(), embeddingRun).Embeddings;
        Assert.Same(embedding, embeddings.Override);
        Assert.Null(embeddings.ModelName);
        Assert.Null(embeddings.Dimensions);
    }

    [Fact]
    public void Run_CannotSetTheDefinitionOnlyMiddleware_AndTheErrorNamesTheMember()
    {
        var run = new AgentRunConfig
        {
            Clients = new ClientsSettings
            {
                Chat = new ChatClientSettings { Middleware = [static (client, _) => client] }
            }
        };

        var error = Fails(() => AgentRunConfigSnapshot.Capture(run, null));

        Assert.Equal("override_not_overridable", error.Code);
        Assert.Equal("run.clients.chat.middleware", error.Path);
        Assert.Equal(error.Path, Fails(() => Resolve(Agent(), run)).Path);

        var embeddings = new AgentRunConfig
        {
            Clients = new ClientsSettings { Embeddings = new EmbeddingsClientSettings { Middleware = [static (client, _) => client] } }
        };
        Assert.Equal("run.clients.embeddings.middleware", Fails(() => Resolve(Agent(), embeddings)).Path);
    }

    // --- credentials the framework inherited --------------------------------------------------------------------------------------

    [Fact]
    public void InheritedCredentials_CannotBeMovedToAnotherEndpointByALaterLayer()
    {
        var inherited = new ChatClientSettings
        {
            Provider = Provider("openai"),
            ModelName = "gpt-parent",
            Endpoint = "https://parent.example/v1",
            AuthenticationIsInherited = true
        };
        var moved = new ChatClientSettings { Endpoint = "https://elsewhere.example/v1" };

        var error = Assert.Throws<ClientSetupException>(() => Settings.Layer(inherited, moved, "clients.chat", "parent", "run"));
        Assert.Equal("RunEndpointRequiresAuthentication", error.Diagnostic.Code);
        Assert.Equal("clients.Chat.endpoint", error.Diagnostic.Path);

        // The same destination, a different model, or a different sampling setting is fine.
        var fine = Settings.Layer(inherited, new ChatClientSettings { Endpoint = "https://parent.example/v1", ModelName = "gpt-run", Temperature = 0.3 }, "clients.chat", "parent", "run");
        Assert.Equal("gpt-run", fine.ModelName);
        Assert.Equal(0.3, fine.Temperature);
        Assert.True(fine.AuthenticationIsInherited);

        // Naming a provider starts fresh, so no inherited credentials are involved.
        var fresh = Settings.Layer(inherited, new ChatClientSettings { Provider = Provider("anthropic"), Endpoint = "https://elsewhere.example/v1" }, "clients.chat", "parent", "run");
        Assert.Equal("anthropic", fresh.Provider!.Key);
        Assert.False(fresh.AuthenticationIsInherited);
    }

    // --- resets -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Reset_AMemberOfAFamily_ReturnsItToTheAgentsValue()
    {
        var agent = Agent();
        var run = Run("""{ "chat": { "temperature": 0.1, "topP": 0.2 } }""");
        Assert.Equal(0.1, Resolve(agent, run).Chat.Temperature);

        var layered = AgentRunConfig.Layer(run, new AgentRunConfig { Resets = R("/clients/chat/temperature") });
        var effective = Resolve(agent, layered);

        Assert.Equal(0.5, effective.Chat.Temperature);
        Assert.Equal(0.2, effective.Chat.TopP);
        Assert.Equal(new[] { "/clients/chat/temperature" }, layered.Resets!);
        Assert.False(Settings.IsSet(layered.Clients.Chat, "temperature"));
    }

    [Fact]
    public void Reset_AWholeFamily_ReturnsItToTheAgentsValue_AndLeavesTheOthers()
    {
        var agent = Agent();
        var run = Run("""{ "chat": { "temperature": 0.1, "modelName": "gpt-run" }, "embeddings": { "dimensions": 8 } }""");

        var layered = AgentRunConfig.Layer(run, new AgentRunConfig { Resets = R("/clients/chat") });
        var effective = Resolve(agent, layered);

        Assert.Equal(agent.Clients.Chat, effective.Chat);
        Assert.Equal(8, effective.Embeddings.Dimensions);
        Assert.Equal(new[] { "/clients/chat" }, layered.Resets!);
    }

    [Fact]
    public void Reset_ALaterValueInAFamily_ExpandsAnEarlierFamilyResetIntoItsMembers()
    {
        var below = Run("""{ "chat": { "temperature": 0.1, "topP": 0.2 } }""");
        var layered = AgentRunConfig.Layer(below, new AgentRunConfig { Resets = R("/clients/chat") }, Run("""{ "chat": { "seed": 7 } }"""));

        Assert.DoesNotContain("/clients/chat", layered.Resets!);
        Assert.Contains("/clients/chat/temperature", layered.Resets!);
        Assert.DoesNotContain("/clients/chat/seed", layered.Resets!);
        var effective = Resolve(Agent(), layered);
        Assert.Equal(0.5, effective.Chat.Temperature);
        Assert.Equal(7, effective.Chat.Seed);
    }

    [Theory]
    [InlineData("/clients/chat/bogus", "override_reset_unknown", "run.resets")]
    [InlineData("/clients/chat/middleware", "override_reset_unknown", "run.resets")]
    [InlineData("/clients/chat/override", "override_reset_unknown", "run.resets")]
    [InlineData("/clients/chat/providerConfig", "override_reset_unknown", "run.resets")]
    [InlineData("/clients", "override_reset_invalid", "run.resets")]
    public void Reset_Errors_NameTheFullPath(string pointer, string code, string path)
    {
        var error = Fails(() => Resolve(Agent(), new AgentRunConfig { Resets = R(pointer) }));
        Assert.Equal((code, path), (error.Code, error.Path));
    }

    [Fact]
    public void Reset_AndASetOfTheSameMemberInOneRun_Conflict()
    {
        var error = Fails(() => Resolve(Agent(), new AgentRunConfig
        {
            Clients = new ClientsSettings { Chat = new ChatClientSettings { Temperature = 0.2 } },
            Resets = R("/clients/chat/temperature")
        }));
        Assert.Equal(("override_reset_conflict", "run.clients.chat.temperature"), (error.Code, error.Path));
    }

    // --- strict documents ----------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("""{ "chat": { "bogus": 1 } }""", "bogus")]
    [InlineData("""{ "chat": { "temperature": "hot" } }""", "temperature")]
    [InlineData("""{ "embeddings": { "dimensions": "wide" } }""", "dimensions")]
    [InlineData("""{ "transport": "auto" }""", "transport")]
    [InlineData("""{ "chat": { "middleware": [] } }""", "middleware")]
    [InlineData("""{ "chat": { "override": {} } }""", "override")]
    public void Json_RefusesWhatItDoesNotKnow_AndNamesTheMember(string clients, string member)
    {
        var error = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig($$"""{ "clients": {{clients}} }"""));
        Assert.Contains(member, error.Path + " " + error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Json_RoundTripsTheWireShape_WithoutTheLocalMembers()
    {
        var chatOverride = ClientOverride<IChatClient>.Borrow(new NullChat(), "test", "local", "test.chat");
        var agent = Agent();
        agent.Clients = agent.Clients with
        {
            Chat = agent.Clients.Chat with { CustomHeaders = ImmutableDictionary<string, string>.Empty.Add("X-Team", "models"), Override = chatOverride }
        };

        var json = JsonNode.Parse(Settings.ToJson(agent.Clients).GetRawText())!.AsObject();

        var chat = json["chat"]!.AsObject();
        Assert.Equal("gpt-agent", (string?)chat["modelName"]);
        Assert.Equal(0.5, (double?)chat["temperature"]);
        Assert.Equal("models", (string?)chat["customHeaders"]!["X-Team"]);
        Assert.Equal("END", (string?)chat["stopSequences"]![0]);
        Assert.False(chat.ContainsKey("override"));
        Assert.False(chat.ContainsKey("middleware"));
        Assert.Equal("chat", (string?)json["transport"]);
        Assert.False(json.ContainsKey("realtime"));   // a family that sets nothing is left out

        var back = Settings.FromJson<ClientsSettings>(JsonSerializer.SerializeToElement(json), "clients", run: false);
        Assert.Equal("gpt-agent", back.Chat.ModelName);
        Assert.Equal("models", back.Chat.CustomHeaders!["X-Team"]);
        Assert.Null(back.Chat.Override);
        Assert.Equal(0.9, back.Chat.TopP);
        Assert.Equal("embed-agent", back.Embeddings.ModelName);
    }

    [Fact]
    public void AgentDocument_CarriesTheClients_AndAnUnknownFamilyMemberIsRefused()
    {
        var agent = HpdAgentConfigSerializer.Deserialize("""
            { "name": "a", "clients": { "chat": { "modelName": "m", "provider": { "key": "openai", "backend": "platform" } }, "textToSpeech": { "voiceId": "v" } } }
            """)!;
        Assert.Equal("m", agent.Clients.Chat.ModelName);
        Assert.Equal("openai", agent.Clients.Chat.Provider!.Key);
        Assert.Equal("v", agent.Clients.TextToSpeech.VoiceId);
        Assert.Null(agent.Clients.GetFamilyConfig(ProviderClientFamily.Realtime));

        Fails(() => HpdAgentConfigSerializer.Deserialize("""{ "name": "a", "clients": { "chat": { "nope": 1 } } }"""));
    }

    private sealed class NullChat : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class NullEmbedding : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
