using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// A hosted runtime whose recipe registers no code agent: it has no default agent, its agents are the stored ones
/// created over HTTP, and every input names its agent.
/// </summary>
public sealed class StoredAgentsOnlyRuntimeTests : IDisposable
{
    private static readonly AgentInputCodec InputCodec = new(ProviderComposition.Create([]));

    private readonly FakeChatClient _chat = new();
    private readonly TestServer _server;
    private readonly HttpClient _client;

    public StoredAgentsOnlyRuntimeTests()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hpd-stored-only-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _server = new TestServer(new WebHostBuilder()
            .UseContentRoot(root)
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddTestApplicationCompositions(_chat).AddHPDAgentRuntime(
                    "stored-only",
                    runtime => runtime
                        .WithFileSessionStore(Path.Combine(root, "sessions"))
                        .WithAgentStore(new JsonAgentStore(Path.Combine(root, "agents"))));
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapGroup("").MapHPDAgent("stored-only"));
            }));
        _client = new HttpClient(_server.CreateHandler()) { BaseAddress = new Uri("http://localhost") };
    }

    [Fact]
    public async Task Runtime_HasNoAgentsAndNoDefault_UntilOneIsStored()
    {
        var host = _server.Services.GetRequiredKeyedService<HPDAgentHost>("stored-only");

        (await _client.GetFromJsonAsync<List<AgentDefinitionDto>>("/agents")).Should().BeEmpty(
            "the runtime's name is not an agent, and the recipe registered none");
        host.Runtime.DefaultAgentId.Should().BeNull();

        var created = await _client.PostAsJsonAsync("/agents", new CreateAgentRequest("helper", StoredConfig("Helper")));
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        var agents = await _client.GetFromJsonAsync<List<AgentDefinitionDto>>("/agents");
        agents.Should().ContainSingle().Which.Should().Match<AgentDefinitionDto>(agent =>
            agent.Id == "helper" && agent.Source == AgentDefinitionSource.Stored && !agent.IsDefault);
    }

    [Fact]
    public async Task InputNamingAStoredAgent_RunsThatAgent()
    {
        _chat.EnqueueTextResponse("stored answer");
        (await _client.PostAsJsonAsync("/agents", new CreateAgentRequest("helper", StoredConfig("Helper"))))
            .EnsureSuccessStatusCode();
        var (sessionId, threadId) = await CreateSessionAsync();

        var submitted = await SubmitAsync(sessionId, threadId, new UserMessagesInputEvent
        {
            AgentId = "helper",
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        });

        submitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await submitted.Content.ReadFromJsonAsync<InputSubmissionDto>())!.Admission.Should().BeOfType<AgentAdmission.Started>();
        await WaitUntilAsync(() => _chat.CapturedRequests.Count >= 1);
        _chat.CapturedRequests[0].Should().Contain(message => message.Role == ChatRole.User && message.Text == "hello");
    }

    [Fact]
    public async Task InputNamingNoAgent_IsRefused()
    {
        (await _client.PostAsJsonAsync("/agents", new CreateAgentRequest("helper", StoredConfig("Helper"))))
            .EnsureSuccessStatusCode();
        var (sessionId, threadId) = await CreateSessionAsync();

        var submitted = await SubmitAsync(sessionId, threadId, new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        });

        submitted.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await submitted.Content.ReadAsStringAsync()).Should().Contain("AgentIdRequired");
        _chat.CapturedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task ForkNamingNoAgent_IsRefused()
    {
        var (sessionId, threadId) = await CreateSessionAsync();

        var forked = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/{threadId}/fork",
            new ForkThreadRequest("fork", null, null, null, null));

        forked.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await forked.Content.ReadAsStringAsync()).Should().Contain("AgentIdRequired");
    }

    [Fact]
    public async Task InputNamingTheRuntimeName_IsNotFound()
    {
        var (sessionId, threadId) = await CreateSessionAsync();

        var submitted = await SubmitAsync(sessionId, threadId, new UserMessagesInputEvent
        {
            AgentId = "stored-only",
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        });

        submitted.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static AgentConfig StoredConfig(string name) => new()
    {
        Name = name,
        MaxAgenticIterations = 10,
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig { Provider = new ProviderReference { Key = "test" }, ModelName = "test-model" }
        }
    };

    private async Task<(string SessionId, string ThreadId)> CreateSessionAsync()
    {
        var sessionId = $"session-{Guid.NewGuid():N}";
        var response = await _client.PostAsJsonAsync("/sessions", new CreateSessionRequest(sessionId));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = await response.Content.ReadFromJsonAsync<SessionDto>();
        return (sessionId, session!.FirstThreadId!);
    }

    private Task<HttpResponseMessage> SubmitAsync(string sessionId, string threadId, AgentInputEvent input) =>
        _client.PostAsync(
            $"/sessions/{sessionId}/threads/{threadId}/inputs",
            new StringContent(InputCodec.Serialize(input), Encoding.UTF8, "application/json"));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("The condition was not met in time.");
            await Task.Delay(20);
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
    }
}
