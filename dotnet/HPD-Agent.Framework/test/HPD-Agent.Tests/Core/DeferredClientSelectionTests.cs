using System.Collections.Concurrent;
using HPD.Agent.Providers;
using HPD.Agent.Providers.OpenAI;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

public sealed class DeferredClientSelectionTests
{
    /// <summary>A subscriber gets an event on its own pump, which can be a moment after the run has thrown.</summary>
    private static async Task<MessageTurnErrorEvent> SingleAsync(ConcurrentQueue<MessageTurnErrorEvent> events)
    {
        for (var attempt = 0; attempt < 100 && events.IsEmpty; attempt++)
            await Task.Delay(50);
        return Assert.Single(events);
    }

    [Fact]
    public async Task OpenAIMissingModel_ReturnsStructuredProviderIssue()
    {
        var definition = new AgentConfig().WithOpenAI("placeholder");
        definition.Clients = definition.Clients with { Chat = definition.Clients.Chat with { ModelName = null } };
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(definition.Name, definition)
            .BuildAsync();
        var events = new ConcurrentQueue<MessageTurnErrorEvent>();
        using var subscription = agent.Subscribe<MessageTurnErrorEvent>(events.Enqueue);

        var exception = await Assert.ThrowsAsync<ClientSetupException>(async () => await agent.RunAsync("hello"));

        Assert.Equal("provider.model_required", exception.Diagnostic.Code);
        Assert.Equal("openai", exception.Diagnostic.ProviderKey);
        Assert.Equal("platform", exception.Diagnostic.BackendKey);
        Assert.Equal(ProviderClientFamily.Chat, exception.Diagnostic.Family);
        Assert.Equal("modelName", exception.Diagnostic.Path);
        Assert.Equal(exception.Diagnostic, (await SingleAsync(events)).ClientSetup);
        Assert.Single(exception.Diagnostic.Issues);
    }

    [Fact]
    public async Task MissingCredential_ReturnsSafeProviderGuidanceToCallerAndEvent()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("HPD-Agent", new AgentConfig().WithOpenAI(
                "test-model",
                authentication: new ApiKeyProviderAuthentication { SecretKey = "missing:ApiKey" }))
            .BuildAsync();
        var events = new ConcurrentQueue<MessageTurnErrorEvent>();
        using var subscription = agent.Subscribe<MessageTurnErrorEvent>(events.Enqueue);

        var exception = await Assert.ThrowsAsync<ProviderAuthenticationException>(async () => await agent.RunAsync("hello"));

        Assert.Equal("SecretNotFound", exception.Diagnostic.Code);
        Assert.Equal("openai", exception.Diagnostic.ProviderKey);
        Assert.Equal(ProviderClientFamily.Chat, exception.Diagnostic.Family);
        Assert.Equal("Configure the selected secret in the host's secret resolver and try again.",
            exception.Diagnostic.Guidance);
        Assert.DoesNotContain("missing:ApiKey", exception.ToString(), StringComparison.Ordinal);
        Assert.Equal(exception.Diagnostic, (await SingleAsync(events)).ClientSetup);
    }

    [Fact]
    public async Task MissingChatProvider_ExposesSameDiagnosticToCallerAndTurnEvent()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("HPD-Agent", new AgentConfig())
            .BuildAsync();
        var events = new ConcurrentQueue<MessageTurnErrorEvent>();
        using var subscription = agent.Subscribe<MessageTurnErrorEvent>(events.Enqueue);

        var exception = await Assert.ThrowsAsync<ClientSetupException>(async () => await agent.RunAsync("hello"));

        Assert.Equal("ProviderDefaultRequired", exception.Diagnostic.Code);
        Assert.Equal(ProviderClientFamily.Chat, exception.Diagnostic.Family);
        var error = await SingleAsync(events);
        Assert.Equal(exception.Diagnostic, error.ClientSetup);
        Assert.Equal("1.0", error.ClientSetup.SchemaVersion);
        var json = TestEventApplication.Codec.Serialize(error);
        var replayed = Assert.IsType<MessageTurnErrorEvent>(TestEventApplication.Codec.DeserializeEvent(json));
        Assert.NotNull(replayed.ClientSetup);
        Assert.Equal(exception.Diagnostic.Code, replayed.ClientSetup.Code);
        Assert.Equal(exception.Diagnostic.Family, replayed.ClientSetup.Family);
    }

    [Fact]
    public async Task UnknownProvider_IsRefusedAtBuild_AndARunSelectingItReturnsTheRegistrationDiagnostic()
    {
        var unknown = new ChatClientSettings
        {
            Provider = new ProviderReference { Key = "not-installed" },
            ModelName = "test-model"
        };
        var definition = new AgentConfig
        {
            Name = "unknown-provider",
            Clients = new ClientsSettings { Chat = unknown }
        };

        // A definition is checked against the runtime's composition when it is registered.
        var refused = await Assert.ThrowsAsync<HPD.Agent.Validation.ValidationException>(() =>
            new AgentRuntimeBuilder()
                .WithEventComposition(TestEventApplication.Composition)
                .AddAgent(definition.Name, definition)
                .BuildAsync());
        Assert.StartsWith(AgentCompositionErrorCodes.ProviderUnknown + ": 'clients.Chat.provider.key'", Assert.Single(refused.Errors));

        // A run's client selection is resolved when the run asks for the client.
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("HPD-Agent", new AgentConfig())
            .BuildAsync();
        var exception = await Assert.ThrowsAsync<ClientSetupException>(async () => await agent.RunAsync(
            "hello", runConfig: new AgentRunConfig { Clients = new ClientsSettings { Chat = unknown } }));

        Assert.Equal("provider.not_registered", exception.Diagnostic.Code);
        Assert.Equal("not-installed", exception.Diagnostic.ProviderKey);
        Assert.Equal("Install and register the selected provider package, or choose a registered provider.",
            exception.Diagnostic.Guidance);
    }

    [Fact]
    public async Task AgentWithoutDefaultClient_CanUseClientSelectedForRun()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("selected at run time");
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("HPD-Agent", new AgentConfig())
            .BuildAsync();

        var result = await agent.RunAsync("hello", runConfig: new AgentRunConfig
        {
            Clients = new ClientsSettings
            {
                Chat = new ChatClientSettings
                {
                    Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat")
                }
            }
        });

        Assert.Equal("selected at run time", result.Text);
        Assert.Single(client.CapturedRequests);
    }
}
