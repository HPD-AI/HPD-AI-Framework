using FluentAssertions;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Tests.Infrastructure;

namespace HPD.Agent.Hosting.Tests.Lifecycle;

public class AgentDefinitionServiceTests : IDisposable
{
    private readonly InMemorySessionStore _store = new(HPD.Agent.Serialization.CoreAgentEventComposition.Instance.Codec);
    private readonly HPDAgentHost _host;
    private readonly AgentDefinitionService _definitions;

    public AgentDefinitionServiceTests()
    {
        _host = TestHosting.Create(_store, agentId: "coded");
        _definitions = new AgentDefinitionService(_host);
    }

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    [Fact]
    public async Task CreateAgent_WithProcessLocalParts_IsAValidationErrorNamingTheirPaths()
    {
        var config = Portable("Local").UseChatClientMiddleware(static (client, _) => client);

        var result = await _definitions.CreateAgentAsync(new CreateAgentRequest("stored", config));

        result.Status.Should().Be(AgentServiceStatus.ValidationError);
        result.Errors.Should().ContainSingle().Which.Key.Should().Be(AgentDefinitionProcessLocalException.ErrorCode);
        result.Errors![AgentDefinitionProcessLocalException.ErrorCode].Should().ContainSingle()
            .Which.Should().Contain("'clients.Chat.middleware[0]'");
        (await _definitions.GetAgentAsync("stored")).Should().BeNull();
    }

    [Fact]
    public async Task CreateAgent_GroupsCompositionErrorsByCode_AndOtherErrorsUnderConfig()
    {
        var config = Portable("Mistaken");
        config = config with { MaxAgenticIterations = 0 };
        config = config with { ToolHarnesses = ["NoSuchHarness"] };
        config = config with { Middlewares = [new MiddlewareReference { Name = "no-such-middleware" }] };

        var result = await _definitions.CreateAgentAsync(new CreateAgentRequest("mistaken", config));

        result.Status.Should().Be(AgentServiceStatus.ValidationError);
        result.Errors!.Keys.Should().BeEquivalentTo(
            AgentCompositionErrorCodes.HarnessUnknown,
            AgentCompositionErrorCodes.MiddlewareUnknown,
            AgentDefinitionErrorCodes.Config);
        result.Errors[AgentCompositionErrorCodes.HarnessUnknown].Should().ContainSingle()
            .Which.Should().Contain("'toolHarnesses[0].name'");
        result.Errors[AgentCompositionErrorCodes.MiddlewareUnknown].Should().ContainSingle()
            .Which.Should().Contain("'middlewares[0].name'");
    }

    [Fact]
    public async Task ChangingACodeAgent_IsAReadOnlyConflict()
    {
        var created = await _definitions.CreateAgentAsync(new CreateAgentRequest("coded", Portable("Shadow")));
        var updated = await _definitions.UpdateAgentAsync(
            "coded", new UpdateAgentRequest(new AgentConfigUpdate { Name = "Renamed" }));
        var deleted = await _definitions.DeleteAgentAsync("coded");

        foreach (var (status, code) in new[]
                 {
                     (created.Status, created.ErrorCode),
                     (updated.Status, updated.ErrorCode),
                     (deleted.Status, deleted.ErrorCode)
                 })
        {
            status.Should().Be(AgentServiceStatus.Conflict);
            code.Should().Be(AgentDefinitionErrorCodes.ReadOnly);
        }
    }

    [Fact]
    public async Task UpdateAgent_SetsAndClearsPlanModePermissionsAndImageHandling()
    {
        (await _definitions.CreateAgentAsync(new CreateAgentRequest("stored", Portable("Stored")))).Status
            .Should().Be(AgentServiceStatus.Success);

        var set = await _definitions.UpdateAgentAsync("stored", new UpdateAgentRequest(new AgentConfigUpdate
        {
            PlanMode = new HPD.Agent.Planning.PlanModeConfig { CustomInstructions = "Plan first." },
            Permissions = new AgentPermissionsConfig
            {
                Overrides = [new HPD.Agent.Permissions.PermissionOverride(
                    new HPD.Agent.Permissions.PermissionOverrideSelector { FunctionName = "Search" }, true)]
            },
            ImageHandling = new HPD.Agent.Middleware.Image.ImageHandlingConfig()
        }));

        set.Status.Should().Be(AgentServiceStatus.Success);
        set.Value!.Config.PlanMode!.CustomInstructions.Should().Be("Plan first.");
        set.Value.Config.Permissions!.Overrides.Should().ContainSingle();
        set.Value.Config.ImageHandling.Should().NotBeNull();

        var cleared = await _definitions.UpdateAgentAsync("stored", new UpdateAgentRequest(new AgentConfigUpdate
        {
            Clear = ["planMode", "permissions", "imageHandling"]
        }));

        cleared.Status.Should().Be(AgentServiceStatus.Success);
        cleared.Value!.Config.PlanMode.Should().BeNull();
        cleared.Value.Config.Permissions.Should().BeNull();
        cleared.Value.Config.ImageHandling.Should().BeNull();
        cleared.Value.Config.Name.Should().Be("Stored");
    }

    [Fact]
    public async Task UpdateAgent_SetsAndClearsVoice()
    {
        (await _definitions.CreateAgentAsync(new CreateAgentRequest("stored", Portable("Stored")))).Status
            .Should().Be(AgentServiceStatus.Success);

        var set = await _definitions.UpdateAgentAsync("stored", new UpdateAgentRequest(new AgentConfigUpdate
        {
            Voice = new VoiceConfig { Greeting = "Hi, this is Acme.", ReadAloud = ReadAloudMode.Always }
        }));

        set.Status.Should().Be(AgentServiceStatus.Success);
        set.Value!.Config.Voice!.Greeting.Should().Be("Hi, this is Acme.");
        set.Value.Config.Voice.ReadAloud.Should().Be(ReadAloudMode.Always);

        var cleared = await _definitions.UpdateAgentAsync("stored", new UpdateAgentRequest(new AgentConfigUpdate
        {
            Clear = ["voice"]
        }));

        cleared.Status.Should().Be(AgentServiceStatus.Success);
        cleared.Value!.Config.Voice.Should().BeNull();
        AgentConfigUpdate.From(set.Value.Config).Clear.Should().NotContain("voice");
        AgentConfigUpdate.From(cleared.Value.Config).Clear.Should().Contain("voice");
    }

    [Fact]
    public async Task ReadingACodeAgent_MapsItsPortablePartAndProcessLocalParts()
    {
        await using var host = new HPDAgentHost(await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(HPD.Agent.Serialization.CoreAgentEventComposition.Instance)
            .WithSessionStore(_store)
            .AddAgent("coded", Portable("Coded").UseChatClientMiddleware(static (client, _) => client))
            .BuildAsync());
        var definitions = new AgentDefinitionService(host);

        var read = await definitions.GetAgentAsync("coded");
        var listed = await definitions.ListAgentsAsync();

        read!.Source.Should().Be(AgentDefinitionSource.Code);
        read.IsDefault.Should().BeTrue();
        read.IsEditable.Should().BeFalse();
        read.Owner.Should().Be("runtime");
        read.Config.Clients.Chat!.Middleware.Should().BeEmpty();
        read.ProcessLocal.Should().ContainSingle()
            .Which.Should().Match<ProcessLocalPartDto>(part =>
                part.Path == "clients.Chat.middleware[0]" && part.Kind == ProcessLocalPartKinds.ClientMiddleware);
        listed.Should().ContainSingle(definition => definition.Id == "coded" && definition.Config.Name == "Coded")
            .Which.ProcessLocal.Should().ContainSingle();
    }

    private static AgentConfig Portable(string name) => new()
    {
        Name = name,
        Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
    };
}
