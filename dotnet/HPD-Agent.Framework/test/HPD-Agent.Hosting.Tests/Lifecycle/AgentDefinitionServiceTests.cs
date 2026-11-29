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
        result.ErrorCode.Should().Be(AgentDefinitionProcessLocalException.ErrorCode);
        result.ErrorMessages.Should().ContainSingle()
            .Which.Should().Contain("'clients.Chat.middleware[0]'");
        (await _definitions.GetAgentAsync("stored")).Should().BeNull();
    }

    [Fact]
    public async Task ReadingACodeAgent_MapsItsPortablePartToTheExistingDtos()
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
        read.Config.Clients.Chat!.Middleware.Should().BeEmpty();
        listed.Should().ContainSingle(summary => summary.Id == "coded" && summary.Name == "Coded");
    }

    private static AgentConfig Portable(string name) => new()
    {
        Name = name,
        Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
    };
}
