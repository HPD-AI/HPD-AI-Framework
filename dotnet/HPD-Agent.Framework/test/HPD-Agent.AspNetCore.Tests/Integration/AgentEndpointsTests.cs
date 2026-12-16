using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// Integration tests for the agent definition routes, each the <c>runtime.Agents</c> read or write of the same name:
/// POST /agents, GET /agents, GET /agents/{id}, PATCH /agents/{id}, DELETE /agents/{id}.
/// </summary>
public class AgentEndpointsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly HttpClient _client;

    public AgentEndpointsTests(TestWebApplicationFactory factory)
    {
        _client = factory.CreateClient();
    }

    // ──────────────────────────────────────────────────────────────────────────
    // POST /agents
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task POST_agents_Creates_StoredAgent()
    {
        var request = MakeCreateRequest("my-agent", "My Agent");

        var response = await _client.PostAsJsonAsync("/agents", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = await response.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        dto.Should().NotBeNull();
        dto!.Id.Should().Be("my-agent");
        dto.Source.Should().Be(AgentDefinitionSource.Stored);
        dto.IsEditable.Should().BeTrue();
        dto.Config.Name.Should().Be("My Agent");
        dto.ProcessLocal.Should().BeEmpty();
        dto.CreatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task POST_agents_NoName_Uses_ConfigName()
    {
        var config = new AgentConfig { Name = "FromConfig", Clients = new AgentClientsConfig { Chat = new ChatClientConfig { Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" }, ModelName = "test-model" } } };
        var request = new CreateAgentRequest("from-config", config);

        var response = await _client.PostAsJsonAsync("/agents", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = await response.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        dto!.Config.Name.Should().Be("FromConfig");
    }

    [Fact]
    public async Task POST_agents_Returns_LocationHeader()
    {
        var request = MakeCreateRequest("located-agent", "Located Agent");

        var response = await _client.PostAsJsonAsync("/agents", request);

        response.Headers.Location.Should().NotBeNull();
        response.Headers.Location!.ToString().Should().Contain("/agents/");
    }

    [Fact]
    public async Task POST_agents_Returns400_WhenConfigInvalid()
    {
        // MaxAgenticIterations = 0 is invalid
        var request = new CreateAgentRequest(
            "bad-agent",
            new AgentConfig { Name = "Bad Agent", MaxAgenticIterations = 0 });

        var response = await _client.PostAsJsonAsync("/agents", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task POST_agents_Returns409_WhenIdAlreadyExists()
    {
        var request = MakeCreateRequest("duplicate-agent", "Duplicate Agent");
        (await _client.PostAsJsonAsync("/agents", request)).EnsureSuccessStatusCode();

        var response = await _client.PostAsJsonAsync("/agents", request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemCodeAsync(response)).Should().Be("agent_definition_exists");
    }

    [Fact]
    public async Task POST_agents_Returns409_For_A_Code_Agents_Id()
    {
        var response = await _client.PostAsJsonAsync("/agents", MakeCreateRequest("test-agent", "Shadow"));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemCodeAsync(response)).Should().Be("agent_definition_read_only");
    }

    [Fact]
    public async Task POST_agents_Returns400_With_Each_Composition_Code_And_Its_Path()
    {
        var config = MakeConfig("Mistaken Agent");
        config = config.WithChatClientConfig(c => c with { Provider = new HPD.Agent.Providers.ProviderReference { Key = "tset" } });
        config = config with { Clients = config.Clients with { Embeddings = new EmbeddingsClientConfig
        {
            Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" },
            ModelName = "test-embeddings"
        } } };
        var content = new AgentConfig().WithToolHarness<ContentToolHarness>().ToolHarnesses[0].Name;
        config = config with { ToolHarnesses = ["NoSuchHarness", new ToolHarnessReference { Name = content, Functions = ["no_such_function"] }] };
        config = config with { Middlewares = [new MiddlewareReference { Name = "no-such-middleware" }] };

        var response = await _client.PostAsJsonAsync("/agents", new CreateAgentRequest("mistaken-agent", config));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        var errors = await ValidationErrorsAsync(response);
        errors.Should().ContainKey("agent_provider_unknown")
            .WhoseValue.Should().ContainSingle().Which.Should().Contain("'clients.Chat.provider.key'").And.Contain("Did you mean 'test'?");
        errors.Should().ContainKey("agent_provider_family_unsupported")
            .WhoseValue.Should().ContainSingle().Which.Should().Contain("'clients.Embeddings.provider.key'");
        errors.Should().ContainKey("agent_harness_unknown")
            .WhoseValue.Should().ContainSingle().Which.Should().Contain("'toolHarnesses[0].name'");
        errors.Should().ContainKey("agent_harness_function_unknown")
            .WhoseValue.Should().ContainSingle().Which.Should().Contain("'toolHarnesses[1].functions[0]'");
        errors.Should().ContainKey("agent_middleware_unknown")
            .WhoseValue.Should().ContainSingle().Which.Should().Contain("'middlewares[0].name'");
        (await _client.GetAsync("/agents/mistaken-agent")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task POST_agents_Returns400_Under_Config_For_An_Error_Without_A_Code()
    {
        var response = await _client.PostAsJsonAsync(
            "/agents",
            new CreateAgentRequest("limit-agent", new AgentConfig { Name = "Limit Agent", MaxAgenticIterations = 0 }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ValidationErrorsAsync(response)).Keys.Should().Equal("config");
    }

    // ──────────────────────────────────────────────────────────────────────────
    // GET /agents
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GET_agents_Returns_AllDefinitions()
    {
        // Arrange — create two agents to ensure at least some exist
        await _client.PostAsJsonAsync("/agents", MakeCreateRequest("list-agent-a", "List Agent A"));
        await _client.PostAsJsonAsync("/agents", MakeCreateRequest("list-agent-b", "List Agent B"));

        // Act
        var response = await _client.GetAsync("/agents");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var agents = await response.Content.ReadFromJsonAsync<List<AgentDefinitionDto>>();
        agents.Should().NotBeNull();
        agents!.Count.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task GET_agents_Returns_Definitions_WithSourceConfigAndProcessLocalParts()
    {
        await _client.PostAsJsonAsync("/agents", MakeCreateRequest("definition-shape-agent", "Definition Shape Agent"));

        var response = await _client.GetAsync("/agents");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var agents = (await response.Content.ReadFromJsonAsync<List<AgentDefinitionDto>>())!;
        var code = agents.Should().ContainSingle(agent => agent.Id == "test-agent").Subject;
        code.Source.Should().Be(AgentDefinitionSource.Code);
        code.IsEditable.Should().BeFalse();
        code.IsDefault.Should().BeTrue();
        code.Owner.Should().Be("runtime");
        code.Config.Name.Should().Be("test-agent");
        var stored = agents.Should().ContainSingle(agent => agent.Id == "definition-shape-agent").Subject;
        stored.Source.Should().Be(AgentDefinitionSource.Stored);
        stored.IsEditable.Should().BeTrue();
        stored.Config.Name.Should().Be("Definition Shape Agent");
        stored.ProcessLocal.Should().BeEmpty();
        // Code agents are listed before stored ones.
        agents.FindIndex(agent => agent.Id == "test-agent")
            .Should().BeLessThan(agents.FindIndex(agent => agent.Id == "definition-shape-agent"));

        var json = await response.Content.ReadAsStringAsync();
        json.Should().Contain("\"source\":\"Code\"").And.Contain("\"processLocal\":[").And.NotContain("\"name\":\"test-agent\",\"createdAt\"");
    }

    [Fact]
    public async Task GET_agents_Includes_Definition_Declared_By_Host_Registration()
    {
        var response = await _client.GetAsync("/agents/test-agent");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var dto = await response.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        dto!.Id.Should().Be("test-agent");
        dto.Source.Should().Be(AgentDefinitionSource.Code);
        dto.CreatedAt.Should().BeNull();
        dto.Metadata.Should().BeNull();
    }

    [Fact]
    public async Task GET_agents_agentId_Describes_A_Code_Agents_Process_Local_Parts()
    {
        await using var factory = new ProcessLocalFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/agents/test-agent");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var dto = (await response.Content.ReadFromJsonAsync<AgentDefinitionDto>())!;
        var part = dto.ProcessLocal.Should().ContainSingle().Subject;
        part.Path.Should().Be("clients.Chat.middleware[0]");
        part.Kind.Should().Be(ProcessLocalPartKinds.ClientMiddleware);
        part.Description.Should().NotBeNullOrWhiteSpace();
        part.Details.Should().NotBeEmpty();
        dto.Config.Clients.Chat!.Middleware.Should().BeEmpty();
    }

    // ──────────────────────────────────────────────────────────────────────────
    // GET /agents/{agentId}
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GET_agents_agentId_Returns_Definition()
    {
        var created = await CreateAgentAsync("Get By Id Agent");

        var response = await _client.GetAsync($"/agents/{created.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var dto = await response.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        dto!.Id.Should().Be(created.Id);
        dto.Config.Name.Should().Be("Get By Id Agent");
    }

    [Fact]
    public async Task GET_agents_agentId_Returns404_WhenMissing()
    {
        var response = await _client.GetAsync("/agents/nonexistent-agent-id");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // PATCH /agents/{agentId}
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PATCH_agents_agentId_Updates_Supplied_Config_Fields()
    {
        var created = await CreateAgentAsync("Before Update");
        var updateRequest = new UpdateAgentRequest(new AgentConfigUpdate
        {
            Name = "After Update",
            MaxAgenticIterations = 20,
            WhenBusy = AgentBusyBehavior.Queue
        });

        var response = await _client.PatchAsJsonAsync($"/agents/{created.Id}", updateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var dto = await response.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        dto!.Config.MaxAgenticIterations.Should().Be(20);
        dto.Config.WhenBusy.Should().Be(AgentBusyBehavior.Queue);
        dto.Config.Name.Should().Be("After Update");
        dto.Config.SystemInstructions.Should().Be(created.Config.SystemInstructions);
        dto.Config.Clients.Chat!.ModelName.Should().Be("test-model");
        dto.UpdatedAt.Should().BeOnOrAfter(created.CreatedAt!.Value);
    }

    [Fact]
    public async Task PATCH_agents_agentId_Replaces_And_Clears_Arrays()
    {
        var config = MakeConfig("Array Agent");
        var content = new AgentConfig().WithToolHarness<ContentToolHarness>().ToolHarnesses[0].Name;
        var question = new AgentConfig().WithToolHarness<QuestionToolHarness>().ToolHarnesses[0].Name;
        config = config with { ToolHarnesses = [content, question] };
        var created = await CreateAgentAsync($"array-{Guid.NewGuid():N}", config);

        var replaced = await _client.PatchAsJsonAsync(
            $"/agents/{created.Id}",
            new UpdateAgentRequest(new AgentConfigUpdate
            {
                ToolHarnesses = [question]
            }));
        var replacedDto = await replaced.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        replacedDto!.Config.ToolHarnesses.Should().ContainSingle()
            .Which.Name.Should().Be(question);

        var cleared = await _client.PatchAsJsonAsync(
            $"/agents/{created.Id}",
            new UpdateAgentRequest(new AgentConfigUpdate
            {
                ToolHarnesses = []
            }));
        var clearedDto = await cleared.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        clearedDto!.Config.ToolHarnesses.Should().BeEmpty();
    }

    [Fact]
    public async Task PATCH_agents_agentId_Clears_Nullable_Sections_With_Explicit_Null()
    {
        var config = MakeConfig("Nullable Agent");
        config = config with { Validation = new ValidationConfig { TimeoutMs = 1234 } };
        var created = await CreateAgentAsync($"nullable-{Guid.NewGuid():N}", config);

        var response = await _client.PatchAsJsonAsync(
            $"/agents/{created.Id}",
            new UpdateAgentRequest(new AgentConfigUpdate
            {
                Clear = ["validation"]
            }));

        response.StatusCode.Should().Be(
            HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var dto = await response.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        dto!.Config.Validation.Should().BeNull();
    }

    [Fact]
    public async Task PATCH_agents_agentId_Updates_And_Clears_Metadata_Independently()
    {
        var request = MakeCreateRequest($"metadata-{Guid.NewGuid():N}", "Metadata Agent");
        request = request with { Metadata = new() { ["team"] = "support" } };
        var createdResponse = await _client.PostAsJsonAsync("/agents", request);
        var created = (await createdResponse.Content.ReadFromJsonAsync<AgentDefinitionDto>())!;

        var metadataResponse = await _client.PatchAsJsonAsync(
            $"/agents/{created.Id}",
            new UpdateAgentRequest
            {
                Metadata = new() { ["team"] = "platform", ["environment"] = "production" }
            });
        metadataResponse.StatusCode.Should().Be(HttpStatusCode.OK, await metadataResponse.Content.ReadAsStringAsync());
        var metadataDto = await metadataResponse.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        metadataDto!.Metadata.Should().NotBeNull();
        metadataDto.Metadata!["team"]!.ToString().Should().Be("platform");
        metadataDto.Config.Should().BeEquivalentTo(created.Config);

        var clearResponse = await _client.PatchAsJsonAsync(
            $"/agents/{created.Id}",
            new UpdateAgentRequest { ClearMetadata = true });
        var cleared = await clearResponse.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        cleared!.Metadata.Should().BeNull();
        cleared.Config.Should().BeEquivalentTo(created.Config);
    }

    [Fact]
    public async Task PATCH_agents_agentId_Returns400_For_Empty_Patch()
    {
        var created = await CreateAgentAsync("Empty Patch Agent");

        var response = await _client.PatchAsJsonAsync(
            $"/agents/{created.Id}",
            new UpdateAgentRequest());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PATCH_agents_agentId_Returns400_For_Unknown_Fields()
    {
        var created = await CreateAgentAsync("Unknown Patch Agent");
        using var content = JsonContent.Create(new { unexpected = true });

        var response = await _client.PatchAsync($"/agents/{created.Id}", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PATCH_agents_agentId_Returns400_For_Unknown_Config_Fields()
    {
        var created = await CreateAgentAsync("Unknown Config Patch Agent");
        using var content = JsonContent.Create(new
        {
            config = new
            {
                name = "Renamed Agent",
                unexpected = true
            }
        });

        var response = await _client.PatchAsync($"/agents/{created.Id}", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PATCH_agents_agentId_Returns404_WhenMissing()
    {
        var updateRequest = new UpdateAgentRequest(new AgentConfigUpdate
        {
            Name = "Doesn't Matter"
        });

        var response = await _client.PatchAsJsonAsync("/agents/no-such-id", updateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PATCH_agents_agentId_Returns400_WhenMergedConfigInvalid()
    {
        var created = await CreateAgentAsync("Valid Before Update");

        var response = await _client.PatchAsJsonAsync(
            $"/agents/{created.Id}",
            new UpdateAgentRequest(new AgentConfigUpdate { MaxAgenticIterations = 0 }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // DELETE /agents/{agentId}
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DELETE_agents_agentId_Removes_Definition()
    {
        var created = await CreateAgentAsync("To Delete Agent");

        var deleteResponse = await _client.DeleteAsync($"/agents/{created.Id}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify it's gone
        var getResponse = await _client.GetAsync($"/agents/{created.Id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PATCH_agents_agentId_Returns409_For_A_Code_Agent()
    {
        var response = await _client.PatchAsJsonAsync(
            "/agents/test-agent",
            new UpdateAgentRequest(new AgentConfigUpdate { Name = "Renamed" }));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemCodeAsync(response)).Should().Be("agent_definition_read_only");
    }

    [Fact]
    public async Task PATCH_agents_agentId_Returns400_With_The_Composition_Code_And_Its_Path()
    {
        var created = await CreateAgentAsync("Patched Into A Mistake");

        var response = await _client.PatchAsJsonAsync(
            $"/agents/{created.Id}",
            new UpdateAgentRequest(new AgentConfigUpdate { ToolHarnesses = ["NoSuchHarness"] }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await ValidationErrorsAsync(response)).Should().ContainKey("agent_harness_unknown")
            .WhoseValue.Should().ContainSingle().Which.Should().Contain("'toolHarnesses[0].name'");
    }

    [Fact]
    public async Task DELETE_agents_agentId_Returns409_For_A_Code_Agent()
    {
        var response = await _client.DeleteAsync("/agents/test-agent");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ProblemCodeAsync(response)).Should().Be("agent_definition_read_only");
        (await _client.GetAsync("/agents/test-agent")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DELETE_agents_agentId_Returns404_WhenMissing()
    {
        var response = await _client.DeleteAsync("/agents/does-not-exist");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Helpers
    // ──────────────────────────────────────────────────────────────────────────

    private static async Task<string?> ProblemCodeAsync(HttpResponseMessage response)
    {
        using var problem = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return problem.RootElement.GetProperty("code").GetString();
    }

    private static async Task<Dictionary<string, string[]>> ValidationErrorsAsync(HttpResponseMessage response)
    {
        using var problem = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return problem.RootElement.GetProperty("errors").EnumerateObject().ToDictionary(
            static property => property.Name,
            static property => property.Value.EnumerateArray().Select(static value => value.GetString()!).ToArray());
    }

    /// <summary>A host whose code agent carries a chat client wrapper, a process-local part.</summary>
    private sealed class ProcessLocalFactory : IAsyncDisposable
    {
        private readonly TestWebApplicationFactory _factory = new(services =>
            services.AddHPDAgentRuntime(
                "test-agent",
                runtime => runtime.AddAgent(
                    "test-agent",
                    TestAgentDefinitions.Create("test-agent")
                        .UseChatClientMiddleware(static (client, _) => client))));

        public HttpClient CreateClient() => _factory.CreateClient();

        public ValueTask DisposeAsync()
        {
            _factory.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static CreateAgentRequest MakeCreateRequest(string agentId, string name) =>
        new(agentId, MakeConfig(name));

    private static AgentConfig MakeConfig(string name) =>
        new()
        {
            Name = name,
            MaxAgenticIterations = 10,
            Clients = new AgentClientsConfig { Chat = new ChatClientConfig { Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" }, ModelName = "test-model" } }
        };

    private async Task<AgentDefinitionDto> CreateAgentAsync(string name)
        => await CreateAgentAsync($"agent-{Guid.NewGuid():N}", MakeConfig(name));

    private async Task<AgentDefinitionDto> CreateAgentAsync(string agentId, AgentConfig config)
    {
        var response = await _client.PostAsJsonAsync("/agents", new CreateAgentRequest(agentId, config));
        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<AgentDefinitionDto>();
        return dto ?? throw new InvalidOperationException("CreateAgent returned null DTO");
    }
}
