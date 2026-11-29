using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// Integration tests for GET /agents/{agentId}/capabilities.
/// </summary>
public class CapabilityEndpointsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly HttpClient _client;

    public CapabilityEndpointsTests(TestWebApplicationFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task GET_capabilities_Returns404_ForUnknownAgent()
    {
        var response = await _client.GetAsync("/agents/no-such-agent/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GET_capabilities_Groups_Functions_Under_Their_ToolHarness()
    {
        await CreateAgentAsync("capability-agent", [ContentHarness]);

        var response = await _client.GetAsync("/agents/capability-agent/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = await response.Content.ReadFromJsonAsync<AgentCapabilitiesDto>();
        dto.Should().NotBeNull();
        dto!.AgentId.Should().Be("capability-agent");

        var content = dto.Harnesses.Should()
            .ContainSingle(harness => harness.Name == "ContentToolHarness").Subject;
        content.Functions.Should().NotBeEmpty();
        content.Functions.Select(function => function.Name).Should().BeInAscendingOrder(StringComparer.Ordinal);

        // A harness container is the harness itself, never listed as one of its functions.
        dto.Harnesses.SelectMany(harness => harness.Functions)
            .Should().NotContain(function => function.Name == content.Name);
        dto.Standalone.Functions.Should().NotContain(function => function.Kind == CapabilityFunctionKind.SubAgent);
        dto.Standalone.SubAgents.All(function => function.Kind == CapabilityFunctionKind.SubAgent)
            .Should().BeTrue();
    }

    [Fact]
    public async Task GET_capabilities_Serializes_Kind_As_String()
    {
        await CreateAgentAsync("capability-kind-agent", [ContentHarness]);

        using var document = JsonDocument.Parse(
            await _client.GetStringAsync("/agents/capability-kind-agent/capabilities"));

        var function = document.RootElement.GetProperty("harnesses")[0].GetProperty("functions")[0];
        function.GetProperty("kind").ValueKind.Should().Be(JsonValueKind.String);
        function.GetProperty("requiresPermission").ValueKind
            .Should().BeOneOf(JsonValueKind.True, JsonValueKind.False);
    }

    [Fact]
    public async Task GET_capabilities_Returns500_WithStableCode_WhenAgentCannotBeBuilt()
    {
        // A definition saved before the runtime's composition lost its harness is refused when the agent is built.
        var store = new InMemoryAgentStore();
        await store.SaveAsync(new StoredAgent
        {
            Id = "unbuildable-agent",
            Config = new AgentConfig
            {
                Name = "unbuildable-agent",
                ToolHarnesses = [new ToolHarnessReference { Name = "NoSuchHarnessForCapabilityTests" }]
            },
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        using var factory = new TestWebApplicationFactory(runtime => runtime.WithAgentStore(store));
        var client = factory.CreateClient();

        var response = await client.GetAsync("/agents/unbuildable-agent/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var body = await response.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().Should().Be("agent_build_failed");
        body.Should().NotContain("NoSuchHarnessForCapabilityTests");
    }

    [Fact]
    public async Task POST_agents_Refuses_A_Harness_Outside_The_Composition()
    {
        var config = new AgentConfig
        {
            Name = "short-name-agent",
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" },
                    ModelName = "test-model"
                }
            },
            ToolHarnesses = [new ToolHarnessReference { Name = "ContentToolHarness" }]
        };

        var response = await _client.PostAsJsonAsync("/agents", new CreateAgentRequest("short-name-agent", config));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(AgentCompositionErrorCodes.HarnessUnknown);
        body.Should().Contain(ContentHarness);
    }

    private static string ContentHarness =>
        new AgentConfig().WithToolHarness<ContentToolHarness>().ToolHarnesses[0].Name;

    private async Task CreateAgentAsync(string agentId, IReadOnlyList<string> harnesses)
    {
        var config = new AgentConfig
        {
            Name = agentId,
            MaxAgenticIterations = 10,
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" },
                    ModelName = "test-model"
                }
            },
            ToolHarnesses = harnesses.Select(name => new ToolHarnessReference { Name = name }).ToList()
        };
        var response = await _client.PostAsJsonAsync("/agents", new CreateAgentRequest(agentId, config));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }
}
