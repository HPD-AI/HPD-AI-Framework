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
        await CreateAgentAsync("capability-agent", ["ContentToolHarness"]);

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
        await CreateAgentAsync("capability-kind-agent", ["ContentToolHarness"]);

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
        await CreateAgentAsync("unbuildable-agent", ["NoSuchHarnessForCapabilityTests"]);

        var response = await _client.GetAsync("/agents/unbuildable-agent/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var body = await response.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().Should().Be("agent_build_failed");
        body.Should().NotContain("NoSuchHarnessForCapabilityTests");
    }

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
