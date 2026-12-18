using FluentAssertions;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote.Tests;

public sealed class DefinitionServiceTests : IClassFixture<RemoteServerFixture>
{
    private readonly RemoteServerFixture _server;

    public DefinitionServiceTests(RemoteServerFixture server) => _server = server;

    private static AgentConfig Config(string name) => new()
    {
        Name = name,
        Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
    };

    [Fact]
    public async Task A_stored_agent_is_created_read_listed_updated_and_deleted_remotely()
    {
        var created = await _server.Remote.Agents.CreateAgentAsync(new CreateAgentRequest("stored-1", Config("stored-1")));
        created.Status.Should().Be(AgentServiceStatus.Success);
        created.Value!.Id.Should().Be("stored-1");
        created.Value.IsEditable.Should().BeTrue();

        Parity.Wire(await _server.Remote.Agents.GetAgentAsync("stored-1"))
            .Should().Be(Parity.Wire(await _server.InProcess.Agents.GetAgentAsync("stored-1")));
        Parity.Wire((await _server.Remote.Agents.ListAgentsAsync()).ToList())
            .Should().Be(Parity.Wire((await _server.InProcess.Agents.ListAgentsAsync()).ToList()));

        var updated = await _server.Remote.Agents.UpdateAgentAsync(
            "stored-1", new UpdateAgentRequest(new AgentConfigUpdate { SystemInstructions = "be brief" }));
        updated.Status.Should().Be(AgentServiceStatus.Success);
        updated.Value!.Config.SystemInstructions.Text.Should().Be("be brief");

        (await _server.Remote.Agents.DeleteAgentAsync("stored-1")).Status.Should().Be(AgentServiceStatus.Success);
        (await _server.InProcess.Agents.GetAgentAsync("stored-1")).Should().BeNull();
    }

    [Fact]
    public async Task A_missing_agent_is_null_to_get_and_not_found_to_update_and_delete_in_both()
    {
        (await _server.InProcess.Agents.GetAgentAsync("missing-agent")).Should().BeNull();
        (await _server.Remote.Agents.GetAgentAsync("missing-agent")).Should().BeNull();
        var update = new UpdateAgentRequest(new AgentConfigUpdate { SystemInstructions = "x" });
        Parity.Same(await _server.InProcess.Agents.UpdateAgentAsync("missing-agent", update),
            await _server.Remote.Agents.UpdateAgentAsync("missing-agent", update));
        Parity.Same(await _server.InProcess.Agents.DeleteAgentAsync("missing-agent"),
            await _server.Remote.Agents.DeleteAgentAsync("missing-agent"));
        var deleted = await _server.Remote.Agents.DeleteAgentAsync("missing-agent");
        deleted.Status.Should().Be(AgentServiceStatus.NotFound);
        deleted.ErrorCode.Should().Be("AgentDefinitionNotFound");
        deleted.ErrorMessage.Should().Contain("missing-agent");
    }

    [Fact]
    public async Task A_duplicate_and_a_code_agent_are_the_same_conflicts()
    {
        await _server.Remote.Agents.CreateAgentAsync(new CreateAgentRequest("dup-agent", Config("dup-agent")));

        var duplicate = new CreateAgentRequest("dup-agent", Config("dup-agent"));
        var inProcess = await _server.InProcess.Agents.CreateAgentAsync(duplicate);
        inProcess.Status.Should().Be(AgentServiceStatus.Conflict);
        inProcess.ErrorCode.Should().Be(AgentDefinitionErrorCodes.Exists);
        Parity.Same(inProcess, await _server.Remote.Agents.CreateAgentAsync(duplicate));

        var code = RemoteServerFixture.DefaultAgentId;
        var delete = await _server.InProcess.Agents.DeleteAgentAsync(code);
        delete.ErrorCode.Should().Be(AgentDefinitionErrorCodes.ReadOnly);
        Parity.Same(delete, await _server.Remote.Agents.DeleteAgentAsync(code));
        var update = new UpdateAgentRequest(new AgentConfigUpdate { SystemInstructions = "x" });
        Parity.Same(await _server.InProcess.Agents.UpdateAgentAsync(code, update),
            await _server.Remote.Agents.UpdateAgentAsync(code, update));
        Parity.Same(
            await _server.InProcess.Agents.CreateAgentAsync(new CreateAgentRequest(code, Config(code))),
            await _server.Remote.Agents.CreateAgentAsync(new CreateAgentRequest(code, Config(code))));
    }

    [Fact]
    public async Task A_definition_the_composition_refuses_is_the_same_keyed_validation_error()
    {
        var bad = new AgentConfig
        {
            Name = "bad",
            Clients = new ClientsSettings
            {
                Chat = new ChatClientSettings { Provider = new HPD.Agent.Providers.ProviderReference { Key = "no-such-provider" }, ModelName = "m" }
            }
        };

        var inProcess = await _server.InProcess.Agents.CreateAgentAsync(new CreateAgentRequest("bad-agent", bad));
        var remote = await _server.Remote.Agents.CreateAgentAsync(new CreateAgentRequest("bad-agent", bad));

        inProcess.Status.Should().Be(AgentServiceStatus.ValidationError);
        inProcess.Errors.Should().NotBeNullOrEmpty();
        Parity.Same(inProcess, remote);
    }

    [Fact]
    public async Task An_empty_update_is_the_same_validation_error()
    {
        await _server.Remote.Agents.CreateAgentAsync(new CreateAgentRequest("empty-update", Config("empty-update")));

        var inProcess = await _server.InProcess.Agents.UpdateAgentAsync("empty-update", new UpdateAgentRequest());
        var remote = await _server.Remote.Agents.UpdateAgentAsync("empty-update", new UpdateAgentRequest());

        inProcess.Status.Should().Be(AgentServiceStatus.ValidationError);
        Parity.Same(inProcess, remote);
    }
}
