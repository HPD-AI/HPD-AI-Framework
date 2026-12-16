using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// The generated run-time overrides of the client configurations (<see cref="ChatClientConfigOverrides"/>,
/// <see cref="AgentClientsConfigOverrides"/>): reading, layering, applying, the provider-switch rule, and what stays
/// definition-only or process-local.
/// </summary>
public sealed class ChatClientConfigOverridesTests
{
    private sealed class PayloadA : IProviderConfig { public string? Value { get; init; } }

    private sealed class OptionsA : IChatRequestOptions
    {
        public string? Value { get; init; }
        public void ApplyTo(ChatOptions options) { }
    }

    private static ChatClientConfigOverrides Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ChatClientConfigOverrides.FromJson(document.RootElement, "run.clients.chat");
    }

    private static AgentClientsConfigOverrides ReadClients(string json)
    {
        using var document = JsonDocument.Parse(json);
        return AgentClientsConfigOverrides.FromJson(document.RootElement, "run.clients");
    }

    private static AgentRunConfigurationException Refused(string json)
        => Assert.Throws<AgentRunConfigurationException>(() => Read(json));

    // --- reading -------------------------------------------------------------------------------------------------

    [Fact]
    public void FromJson_ReadsThePortableMembers_AndApplyLayersThemOverTheDefinition()
    {
        var layer = Read("""
            { "modelName": "run-model", "temperature": 0.2, "topP": 0.9, "maxOutputTokens": 64, "stopSequences": ["END"],
              "endpoint": "https://run.example/v1", "customHeaders": { "x-run": "1" },
              "provider": { "key": "openai", "backend": "platform" },
              "reasoning": { "effort": "High" } }
            """);
        var definition = new ChatClientConfig
        {
            ModelName = "agent-model",
            Temperature = 0.7,
            Seed = 5,
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low, Output = ReasoningOutput.Summary }
        };

        var effective = layer.Apply(definition, "run.clients.chat");

        Assert.Equal("run-model", effective.ModelName);
        Assert.Equal(0.2, effective.Temperature);
        Assert.Equal(0.9, effective.TopP);
        Assert.Equal(64, effective.MaxOutputTokens);
        Assert.Equal(5, effective.Seed);
        Assert.Equal(["END"], effective.StopSequences);
        Assert.Equal("https://run.example/v1", effective.Endpoint);
        Assert.Equal("1", effective.CustomHeaders!["x-run"]);
        Assert.Equal("openai", effective.Provider!.Key);
        Assert.Equal("platform", effective.Provider.Backend);
        // Nested sections merge member by member: the run changed the effort, the agent's output stays.
        Assert.Equal(ReasoningEffort.High, effective.Reasoning!.Effort);
        Assert.Equal(ReasoningOutput.Summary, effective.Reasoning.Output);
    }

    [Theory]
    [InlineData("""{ "middleware": [] }""", "override_not_overridable", "run.clients.chat.middleware")]
    [InlineData("""{ "temprature": 0.1 }""", "override_unknown_member", "run.clients.chat.temprature")]
    [InlineData("""{ "Temperature": 0.1 }""", "override_unknown_member", "run.clients.chat.Temperature")]
    [InlineData("""{ "temperature": "hot" }""", "override_invalid_value", "run.clients.chat.temperature")]
    [InlineData("""{ "stopSequences": "END" }""", "override_invalid_value", "run.clients.chat.stopSequences")]
    [InlineData("""{ "reasoning": { "effort": "extreme" } }""", "override_invalid_value", "run.clients.chat.reasoning.effort")]
    [InlineData("""{ "reasoning": { "depth": 1 } }""", "override_unknown_member", "run.clients.chat.reasoning.depth")]
    [InlineData("""{ "provider": "openai" }""", "override_invalid_value", "run.clients.chat.provider")]
    [InlineData("""{ "temperature": 0.1, "temperature": 0.2 }""", "override_duplicate_member", "run.clients.chat.temperature")]
    [InlineData("""[]""", "override_invalid_type", "run.clients.chat")]
    public void FromJson_RefusesBadInput_WithTheFullPath(string json, string code, string path)
    {
        var error = Refused(json);

        Assert.Equal(code, error.Code);
        Assert.Equal(path, error.Path);
        Assert.Contains(path, error.Message);
    }

    [Fact]
    public void FromJson_RefusesTheMiddleware_BecauseItIsDefinitionOnly()
    {
        var error = Refused("""{ "middleware": [] }""");

        Assert.Equal("override_not_overridable", error.Code);
        Assert.Equal("run.clients.chat.middleware", error.Path);
        Assert.Contains("cannot be changed for a run", error.Message);
    }

    [Theory]
    [InlineData("providerConfig")]
    [InlineData("providerOptions")]
    [InlineData("override")]
    [InlineData("configureOptions")]
    public void FromJson_DoesNotReadTheProcessLocalOrOutOfBandMembers(string member)
    {
        // Provider payloads are bound by the run configuration serializer; client objects and delegates are code.
        var error = Refused("{ \"" + member + "\": {} }");

        Assert.Equal("override_member_not_readable", error.Code);
        Assert.Equal("run.clients.chat." + member, error.Path);
    }

    [Fact]
    public void FromJson_AnExplicitNull_ClearsANullableDefinitionMember()
    {
        var layer = Read("""{ "temperature": null, "endpoint": null }""");

        var effective = layer.Apply(new ChatClientConfig { Temperature = 0.4, Endpoint = "https://agent.example" }, "run.clients.chat");

        Assert.Null(effective.Temperature);
        Assert.Null(effective.Endpoint);
    }

    [Fact]
    public void FromJson_ResetGivesTheMemberBackToTheDefinition()
    {
        var layer = Read("""{ "modelName": "run-model", "resets": ["/temperature"] }""");
        var definition = new ChatClientConfig { ModelName = "agent-model", Temperature = 0.4 };

        var effective = layer.Apply(definition, "run.clients.chat");

        Assert.Equal("run-model", effective.ModelName);
        Assert.Equal(0.4, effective.Temperature);
        Assert.Equal("override_reset_unknown", Refused("""{ "resets": ["/middleware"] }""").Code);
        Assert.Equal("override_reset_conflict", Refused("""{ "temperature": 1, "resets": ["/temperature"] }""").Code);
    }

    [Fact]
    public void ToJson_WritesOnlyThePortableMembers()
    {
        var layer = new ChatClientConfigOverrides
        {
            ModelName = "m",
            Temperature = 0.3,
            ProviderConfig = OverrideValue<IProviderConfig?>.Of(new PayloadA { Value = "secret-ish" }),
            ProviderOptions = OverrideValue<IChatRequestOptions?>.Of(new OptionsA())
        };

        var json = layer.ToJson();

        Assert.Equal("m", json.GetProperty("modelName").GetString());
        Assert.Equal(0.3, json.GetProperty("temperature").GetDouble());
        Assert.False(json.TryGetProperty("providerConfig", out _));
        Assert.False(json.TryGetProperty("providerOptions", out _));
        Assert.False(json.TryGetProperty("override", out _));
    }

    // --- the family set ------------------------------------------------------------------------------------------

    [Fact]
    public void ClientsFromJson_ReadsEveryFamilyAndTheTransport()
    {
        var clients = ReadClients("""
            { "transport": "realtime", "chat": { "modelName": "c" }, "decision": { "modelName": "d" },
              "textToSpeech": { "modelName": "t" }, "realtime": { "transcription": { "modelName": "w" } } }
            """);

        Assert.Equal(AgentModelTransportMode.Realtime, clients.Transport.GetValueOrDefault());
        Assert.Equal("c", clients.Chat.GetValueOrDefault()!.ModelName.GetValueOrDefault());
        Assert.Equal("d", clients.Decision.GetValueOrDefault()!.ModelName.GetValueOrDefault());
        Assert.Equal("t", clients.TextToSpeech.GetValueOrDefault()!.ModelName.GetValueOrDefault());
        Assert.Equal("w", clients.Realtime.GetValueOrDefault()!.Transcription.GetValueOrDefault()!.ModelName.GetValueOrDefault());
    }

    [Theory]
    [InlineData("""{ "chat": { "middleware": [] } }""", "override_not_overridable", "run.clients.chat.middleware")]
    [InlineData("""{ "decision": { "middleware": [] } }""", "override_not_overridable", "run.clients.decision.middleware")]
    [InlineData("""{ "transport": "carrier-pigeon" }""", "override_invalid_value", "run.clients.transport")]
    [InlineData("""{ "chat": 7 }""", "override_invalid_type", "run.clients.chat")]
    [InlineData("""{ "image": {} }""", "override_unknown_member", "run.clients.image")]
    public void ClientsFromJson_RefusesBadInput_WithTheFamilyInThePath(string json, string code, string path)
    {
        var error = Assert.Throws<AgentRunConfigurationException>(() => ReadClients(json));

        Assert.Equal(code, error.Code);
        Assert.Equal(path, error.Path);
    }

    [Fact]
    public void ClientsApply_OverlaysEachFamily_AndKeepsTheOnesTheRunDoesNotMention()
    {
        var definition = new AgentClientsConfig
        {
            Chat = new ChatClientConfig { ModelName = "agent-chat", Temperature = 0.5 },
            Decision = new DecisionClientConfig { ModelName = "agent-decision" },
            Transport = AgentModelTransportMode.Chat
        };
        var run = ReadClients("""{ "chat": { "modelName": "run-chat" }, "transport": "realtime" }""");

        var effective = run.Apply(definition, "run.clients");

        Assert.Equal("run-chat", effective.Chat!.ModelName);
        Assert.Equal(0.5, effective.Chat.Temperature);
        Assert.Equal("agent-decision", effective.Decision!.ModelName);
        Assert.Equal(AgentModelTransportMode.Realtime, effective.Transport);
    }

    // --- layering ------------------------------------------------------------------------------------------------

    [Fact]
    public void Layer_HigherWinsMemberByMember_AndFamiliesFromEitherSideSurvive()
    {
        var lower = ReadClients("""{ "chat": { "modelName": "low", "temperature": 0.1 }, "decision": { "modelName": "d" } }""");
        var higher = ReadClients("""{ "chat": { "modelName": "high", "topP": 0.8 }, "transport": "realtime" }""");

        var layered = AgentClientsConfigOverrides.Layer(lower, higher);
        var chat = layered.Chat.GetValueOrDefault()!;

        Assert.Equal("high", chat.ModelName.GetValueOrDefault());
        Assert.Equal(0.1, chat.Temperature.GetValueOrDefault());
        Assert.Equal(0.8, chat.TopP.GetValueOrDefault());
        Assert.Equal("d", layered.Decision.GetValueOrDefault()!.ModelName.GetValueOrDefault());
        Assert.Equal(AgentModelTransportMode.Realtime, layered.Transport.GetValueOrDefault());
    }

    [Fact]
    public void Layer_OnMembersThatDoNotConflict_IsTheUnionInEitherOrder_AndAppliesLikeTwoSuccessiveOverlays()
    {
        var a = new ChatClientConfigOverrides { ModelName = "m", Temperature = 0.2 };
        var b = new ChatClientConfigOverrides { TopP = 0.9, Seed = 3 };
        var definition = new ChatClientConfig { MaxOutputTokens = 10 };

        var ab = ChatClientConfigOverrides.Layer(a, b);
        var ba = ChatClientConfigOverrides.Layer(b, a);

        Assert.Equal(ab.Apply(definition), ba.Apply(definition));
        Assert.Equal(b.Apply(a.Apply(definition)), ab.Apply(definition));
        Assert.Equal(new ChatClientConfig { MaxOutputTokens = 10, ModelName = "m", Temperature = 0.2, TopP = 0.9, Seed = 3 }, ab.Apply(definition));
    }

    [Fact]
    public void Layer_AResetInTheHigherLayer_DropsTheLowerValue()
    {
        var lower = new ChatClientConfigOverrides { Temperature = 0.2, TopP = 0.7 };
        var higher = Read("""{ "resets": ["/temperature"] }""");

        var effective = ChatClientConfigOverrides.Layer(lower, higher).Apply(new ChatClientConfig { Temperature = 0.9 });

        Assert.Equal(0.9, effective.Temperature);
        Assert.Equal(0.7, effective.TopP);
    }

    [Fact]
    public void Layer_APayloadIsReplacedAsAWhole_NeverMerged()
    {
        var first = new PayloadA { Value = "first" };
        var second = new PayloadA { Value = "second" };
        var firstOptions = new OptionsA { Value = "first" };
        var secondOptions = new OptionsA { Value = "second" };
        var lower = new ChatClientConfigOverrides
        {
            ProviderConfig = OverrideValue<IProviderConfig?>.Of(first),
            ProviderOptions = OverrideValue<IChatRequestOptions?>.Of(firstOptions)
        };
        var higher = new ChatClientConfigOverrides
        {
            ProviderConfig = OverrideValue<IProviderConfig?>.Of(second),
            ProviderOptions = OverrideValue<IChatRequestOptions?>.Of(secondOptions)
        };

        var effective = ChatClientConfigOverrides.Layer(lower, higher).Apply(new ChatClientConfig());

        Assert.Same(second, effective.ProviderConfig);
        Assert.Same(secondOptions, effective.ProviderOptions);
    }

    // --- the provider switch -------------------------------------------------------------------------------------

    private static ChatClientConfigOverrides ProviderLayer(string key, string? model = null) => new()
    {
        Provider = new ProviderReference { Key = key },
        ModelName = model,
        Endpoint = $"https://{key}.example/v1",
        CustomHeaders = ImmutableDictionary<string, string>.Empty.Add("x-provider", key),
        ProviderConfig = OverrideValue<IProviderConfig?>.Of(new PayloadA { Value = key }),
        ProviderOptions = OverrideValue<IChatRequestOptions?>.Of(new OptionsA { Value = key })
    };

    [Fact]
    public void Layer_AHigherLayerThatSwitchesProvider_StartsTheFamilyFresh()
    {
        var lower = ProviderLayer("openai", "gpt");
        var higher = new ChatClientConfigOverrides { Provider = new ProviderReference { Key = "anthropic" }, ModelName = "claude" };

        var effective = ChatClientConfigOverrides.Layer(lower, higher).Apply(new ChatClientConfig());

        Assert.Equal("anthropic", effective.Provider!.Key);
        Assert.Equal("claude", effective.ModelName);
        Assert.Null(effective.ProviderConfig);
        Assert.Null(effective.ProviderOptions);
        Assert.Null(effective.Endpoint);
        Assert.Null(effective.CustomHeaders);
    }

    [Fact]
    public void Layer_ALayerThatRepeatsTheProvider_KeepsWhatTheLowerLayerGave()
    {
        var lower = ProviderLayer("openai", "gpt");
        var higher = new ChatClientConfigOverrides { Provider = new ProviderReference { Key = "OpenAI" }, ModelName = "gpt-2" };

        var effective = ChatClientConfigOverrides.Layer(lower, higher).Apply(new ChatClientConfig());

        Assert.Equal("gpt-2", effective.ModelName);
        Assert.Equal("https://openai.example/v1", effective.Endpoint);
        Assert.Equal("openai", effective.CustomHeaders!["x-provider"]);
        Assert.Equal("openai", Assert.IsType<PayloadA>(effective.ProviderConfig).Value);
        Assert.Equal("openai", Assert.IsType<OptionsA>(effective.ProviderOptions).Value);
    }

    [Fact]
    public void Layer_AHigherLayerWithNoProvider_KeepsTheEffectiveOne()
    {
        var lower = ProviderLayer("openai", "gpt");
        var higher = new ChatClientConfigOverrides { ModelName = "gpt-2" };

        var effective = ChatClientConfigOverrides.Layer(lower, higher).Apply(new ChatClientConfig());

        Assert.Equal("openai", effective.Provider!.Key);
        Assert.Equal("openai", Assert.IsType<PayloadA>(effective.ProviderConfig).Value);
    }

    [Fact]
    public void Apply_ALayerThatSwitchesProvider_DropsTheDefinitionsProviderBoundMembers_ButNotItsModelOrSettings()
    {
        var definition = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "openai" },
            ModelName = "gpt",
            Temperature = 0.4,
            Endpoint = "https://openai.example/v1",
            CustomHeaders = ImmutableDictionary<string, string>.Empty.Add("x", "1"),
            ProviderConfig = new PayloadA { Value = "agent" },
            ProviderOptions = new OptionsA { Value = "agent" }
        };
        var layer = new ChatClientConfigOverrides { Provider = new ProviderReference { Key = "anthropic" } };

        var effective = layer.Apply(definition);

        Assert.Equal("anthropic", effective.Provider!.Key);
        Assert.Null(effective.Endpoint);
        Assert.Null(effective.CustomHeaders);
        Assert.Null(effective.ProviderConfig);
        Assert.Null(effective.ProviderOptions);
        Assert.Equal("gpt", effective.ModelName);
        Assert.Equal(0.4, effective.Temperature);
    }

    [Fact]
    public void Apply_ALayerThatKeepsTheProvider_OrGivesNone_KeepsTheDefinitionsProviderBoundMembers()
    {
        var definition = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "openai" },
            Endpoint = "https://openai.example/v1",
            ProviderConfig = new PayloadA { Value = "agent" }
        };

        var same = new ChatClientConfigOverrides { Provider = new ProviderReference { Key = "openai" }, ModelName = "x" }.Apply(definition);
        var none = new ChatClientConfigOverrides { ModelName = "y" }.Apply(definition);

        Assert.Equal("https://openai.example/v1", same.Endpoint);
        Assert.Equal("agent", Assert.IsType<PayloadA>(same.ProviderConfig).Value);
        Assert.Equal("https://openai.example/v1", none.Endpoint);
        Assert.Equal("agent", Assert.IsType<PayloadA>(none.ProviderConfig).Value);
    }

    [Fact]
    public void Apply_APayloadTheSwitchingLayerBringsItself_IsKept()
    {
        var definition = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "openai" },
            ProviderConfig = new PayloadA { Value = "agent" }
        };
        var layer = ProviderLayer("anthropic");

        var effective = layer.Apply(definition);

        Assert.Equal("anthropic", Assert.IsType<PayloadA>(effective.ProviderConfig).Value);
        Assert.Equal("https://anthropic.example/v1", effective.Endpoint);
    }

    // --- process-local members -----------------------------------------------------------------------------------

    [Fact]
    public void Layer_ARuntimeOverride_IsLayeredLikeAnyMember_AndWinsOverTheProviderSelection()
    {
        var client = new TestChatClients.Probe();
        var lower = new ChatClientConfigOverrides { Override = ClientOverride<IChatClient>.Borrow(client, "t", "local", "t.chat") };
        var higher = new ChatClientConfigOverrides { Provider = new ProviderReference { Key = "anthropic" }, ModelName = "claude" };

        var layered = ChatClientConfigOverrides.Layer(lower, higher);
        var effective = layered.Apply(new ChatClientConfig());

        // The switch drops provider-bound members; it does not drop the code-supplied client, which wins over them.
        Assert.NotNull(effective.Override);
        Assert.Same(client, effective.Override!.Client);
        Assert.Equal("anthropic", effective.Provider!.Key);
        Assert.True(ProviderClientConfigs.HasRuntimeOverride(layered));
    }

    [Fact]
    public void Layer_AHigherOverride_ReplacesTheLowerOneAsAWhole()
    {
        var first = ClientOverride<IChatClient>.Borrow(new TestChatClients.Probe(), "t", "local", "t.one");
        var second = ClientOverride<IChatClient>.Borrow(new TestChatClients.Probe(), "t", "local", "t.two");

        var effective = ChatClientConfigOverrides.Layer(
            new ChatClientConfigOverrides { Override = first },
            new ChatClientConfigOverrides { Override = second }).Apply(new ChatClientConfig());

        Assert.Same(second, effective.Override);
    }

    [Fact]
    public void FromDefinition_SpecifiesEveryMemberTheDefinitionGives_AndApplyingItReproducesTheDefinition()
    {
        var definition = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "openai" },
            ModelName = "gpt",
            Temperature = 0.4,
            StopSequences = ["A", "B"],
            ProviderConfig = new PayloadA { Value = "p" }
        };

        var layer = ChatClientConfigOverrides.FromDefinition(definition);

        Assert.Equal(definition, layer.Apply(new ChatClientConfig()));
        Assert.True(layer.ModelName.IsSpecified);
        Assert.False(layer.TopP.IsSpecified);
        Assert.Contains("ModelName", layer.SpecifiedMembers());
    }

    // --- the run configuration -----------------------------------------------------------------------------------

    [Fact]
    public void AgentRunConfig_RoundTripsItsClientsThroughJson()
    {
        var run = new AgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides
            {
                Transport = AgentModelTransportMode.Realtime,
                Chat = new ChatClientConfigOverrides
                {
                    Provider = new ProviderReference { Key = "openai", Backend = "platform" },
                    ModelName = "gpt",
                    Temperature = 0.3,
                    StopSequences = ImmutableArray.Create("END")
                }
            }
        };

        var json = JsonSerializer.Serialize(run, global::HPDJsonContext.Default.AgentRunConfig);
        var read = JsonSerializer.Deserialize(json, global::HPDJsonContext.Default.AgentRunConfig)!;

        Assert.Equal(AgentModelTransportMode.Realtime, read.Clients.Transport.GetValueOrDefault());
        var chat = read.Clients.Chat.GetValueOrDefault()!;
        Assert.Equal("openai", chat.Provider.GetValueOrDefault()!.Key);
        Assert.Equal("platform", chat.Provider.GetValueOrDefault()!.Backend);
        Assert.Equal("gpt", chat.ModelName.GetValueOrDefault());
        Assert.Equal(0.3, chat.Temperature.GetValueOrDefault());
        Assert.Equal(["END"], chat.StopSequences.GetValueOrDefault());
        Assert.False(chat.TopP.IsSpecified);
    }

    [Fact]
    public void AgentRunConfig_RefusesTheMiddlewareInAClientsDocument()
    {
        const string json = """{ "clients": { "chat": { "middleware": [] } } }""";

        var error = Assert.ThrowsAny<Exception>(() =>
            JsonSerializer.Deserialize(json, global::HPDJsonContext.Default.AgentRunConfig));

        var refused = error as AgentRunConfigurationException ?? error.InnerException as AgentRunConfigurationException;
        Assert.NotNull(refused);
        Assert.Equal("override_not_overridable", refused!.Code);
        Assert.EndsWith("chat.middleware", refused.Path);
    }

    [Fact]
    public void AgentRunConfig_Layer_CombinesClientsWithTheGeneratedLayer()
    {
        var lower = new AgentRunConfig { Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { ModelName = "low", Temperature = 0.1 } } };
        var higher = new AgentRunConfig { Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { ModelName = "high" } } };

        var layered = AgentRunConfig.Layer(lower, higher).Clients.Chat.GetValueOrDefault()!;

        Assert.Equal("high", layered.ModelName.GetValueOrDefault());
        Assert.Equal(0.1, layered.Temperature.GetValueOrDefault());
    }

    private static class TestChatClients
    {
        internal sealed class Probe : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }
    }
}
