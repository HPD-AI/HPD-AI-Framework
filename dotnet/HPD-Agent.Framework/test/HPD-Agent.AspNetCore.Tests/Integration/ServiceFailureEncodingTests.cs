using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using HPD.Agent.AspNetCore.DependencyInjection;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// Every failed <see cref="AgentServiceResult"/> reaches HTTP through ServiceProblems: NotFound is a 404 problem that has a <c>code</c> and <c>detail</c> only when the service attached them, a
/// conflict is a 409 problem and a refusal is a 400 validation problem, both carrying the service's error code in a
/// <c>code</c> extension and the full <c>errors</c> map.
/// </summary>
public class ServiceFailureEncodingTests
{
    private const string Code = "ThreadExecutionActive";
    private const string Message = "A thread execution is active.";

    public enum Failure { NotFound, NotFoundWithDetail, Conflict, Validation, KeyedValidation }

    private static readonly (string Name, HttpMethod Method, string Url, object? Body)[] ThreadRoutes =
    [
        ("ListThreads", HttpMethod.Get, "/sessions/s/threads", null),
        ("GetThreadGraph", HttpMethod.Get, "/sessions/s/thread-graph", null),
        ("GetThread", HttpMethod.Get, "/sessions/s/threads/t", null),
        ("CreateThread", HttpMethod.Post, "/sessions/s/threads", new CreateThreadRequest("t", null, null, null)),
        ("ForkThread", HttpMethod.Post, "/sessions/s/threads/t/fork", new ForkThreadRequest(null, null, null, null, null)),
        ("UpdateThread", HttpMethod.Patch, "/sessions/s/threads/t", new UpdateThreadRequest(null, null, null)),
        ("DeleteThread", HttpMethod.Delete, "/sessions/s/threads/t", null),
        ("ListThreadExecutions", HttpMethod.Get, "/sessions/s/threads/t/executions", null),
        ("QueryExecutions", HttpMethod.Get, "/executions?agentId=a", null),
        ("GetThreadExecution", HttpMethod.Get, "/sessions/s/threads/t/executions/e", null),
        ("CancelThreadExecution", HttpMethod.Post, "/sessions/s/threads/t/executions/e/cancel", null),
        ("ListContent", HttpMethod.Get, "/sessions/s/threads/t/content", null),
        ("DownloadContent", HttpMethod.Get, "/sessions/s/threads/t/content/c", null),
        ("DeleteContent", HttpMethod.Delete, "/sessions/s/threads/t/content/c", null),
        ("GetAgentCapabilities", HttpMethod.Get, "/agents/a/capabilities", null),
        ("CreateAgent", HttpMethod.Post, "/agents", new CreateAgentRequest("a", new AgentConfig { Name = "a" })),
        ("UpdateAgent", HttpMethod.Patch, "/agents/a", new UpdateAgentRequest()),
        ("DeleteAgent", HttpMethod.Delete, "/agents/a", null),
    ];

    public static IEnumerable<object[]> Cases()
    {
        foreach (var route in ThreadRoutes)
        foreach (var failure in Enum.GetValues<Failure>())
        {
            // NotFound is only a defined outcome for routes that address an existing resource.
            if (failure is Failure.NotFound or Failure.NotFoundWithDetail && route.Name is "CreateAgent") continue;
            yield return [route.Name, failure];
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Failed_result_is_encoded_one_way(string route, Failure failure)
    {
        var (_, method, url, body) = ThreadRoutes.Single(r => r.Name == route);
        using var factory = new TestWebApplicationFactory(services => Script(services, failure));
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType());

        using var response = await factory.CreateClient().SendAsync(request);

        switch (failure)
        {
            case Failure.NotFound:
                response.StatusCode.Should().Be(HttpStatusCode.NotFound, route);
                using (var bare = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
                {
                    bare.RootElement.TryGetProperty("code", out _).Should().BeFalse(route);
                    bare.RootElement.TryGetProperty("detail", out _).Should().BeFalse(route);
                }
                return;
            case Failure.NotFoundWithDetail:
                response.StatusCode.Should().Be(HttpStatusCode.NotFound, route);
                using (var detailed = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
                {
                    detailed.RootElement.GetProperty("code").GetString().Should().Be(Code, route);
                    detailed.RootElement.GetProperty("detail").GetString().Should().Be(Message, route);
                }
                return;
            case Failure.Conflict:
                response.StatusCode.Should().Be(HttpStatusCode.Conflict, route);
                break;
            default:
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest, route);
                break;
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var expectedCode = failure == Failure.KeyedValidation ? "First" : Code;
        root.GetProperty("code").GetString().Should().Be(expectedCode, route);
        var errors = root.GetProperty("errors");
        if (failure == Failure.KeyedValidation)
        {
            errors.GetProperty("First")[0].GetString().Should().Be("one");
            errors.GetProperty("Second")[0].GetString().Should().Be("two");
        }
        else
        {
            errors.GetProperty(Code)[0].GetString().Should().Be(Message);
        }
    }

    [Fact]
    public async Task Conflict_without_an_error_code_uses_the_endpoints_fallback_code()
    {
        using var factory = new TestWebApplicationFactory(services => services.AddSingleton<IHPDAgentHostingServicesProvider>(sp =>
            new ScriptedProvider(sp, Failure.Conflict, withCode: false)));

        using var response = await factory.CreateClient().PostAsJsonAsync(
            "/sessions/s/threads", new CreateThreadRequest("t", null, null, null));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("code").GetString().Should().Be("CreateThreadError");
        json.RootElement.GetProperty("errors").GetProperty("CreateThreadError")[0].GetString()
            .Should().Be("Create thread failed.");
    }

    [Fact]
    public async Task Creating_a_thread_whose_id_exists_is_a_409_with_ThreadAlreadyExists()
    {
        using var factory = new TestWebApplicationFactory();
        var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/sessions", new { });
        created.EnsureSuccessStatusCode();
        using var session = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var sessionId = session.RootElement.GetProperty("id").GetString();
        var request = new CreateThreadRequest("dup", null, null, null);
        (await client.PostAsJsonAsync($"/sessions/{sessionId}/threads", request)).EnsureSuccessStatusCode();

        using var response = await client.PostAsJsonAsync($"/sessions/{sessionId}/threads", request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("code").GetString().Should().Be(ThreadServiceErrorCodes.ThreadAlreadyExists);
        json.RootElement.GetProperty("detail").GetString()
            .Should().Be($"Thread 'dup' already exists in session '{sessionId}'.");
    }

    [Fact]
    public async Task DeleteContent_validation_failure_is_not_a_204()
    {
        using var factory = new TestWebApplicationFactory(services => Script(services, Failure.Validation));
        using var response = await factory.CreateClient().DeleteAsync("/sessions/s/threads/t/content/c");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Unexpected_exception_in_ListThreads_is_a_500_not_a_validation_problem()
    {
        using var factory = new TestWebApplicationFactory(services => Script(services, Failure.Conflict, throws: true));
        var act = async () => await factory.CreateClient().GetAsync("/sessions/s/threads");
        // The test server rethrows unhandled exceptions; a validation problem would have returned a 400.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
    }

    private static void Script(IServiceCollection services, Failure failure, bool throws = false) =>
        services.AddSingleton<IHPDAgentHostingServicesProvider>(sp => new ScriptedProvider(sp, failure, throws: throws));

    private sealed class ScriptedProvider : IHPDAgentHostingServicesProvider
    {
        private readonly HPDAgentHostingServices _services;

        public ScriptedProvider(IServiceProvider sp, Failure failure, bool withCode = true, bool throws = false)
        {
            var real = new HPDAgentHostingServicesProvider(sp.GetRequiredService<HPDAgentRuntimeRegistry>()).Get("test-agent");
            var script = new ScriptedFailure(failure, withCode, throws);
            _services = real with
            {
                Threads = new FailingThreads(script),
                ThreadExecutions = new FailingExecutions(script),
                Content = new FailingContent(script),
                Capabilities = new FailingCapabilities(script),
                Agents = new FailingAgents(script)
            };
        }

        public HPDAgentHostingServices Get(string name) => _services;
    }

    private sealed record ScriptedFailure(Failure Failure, bool WithCode, bool Throws)
    {
        public AgentServiceResult<T> Of<T>()
        {
            if (Throws) throw new InvalidOperationException("boom");
            return Failure switch
            {
                Failure.NotFound => AgentServiceResult<T>.NotFound,
                Failure.NotFoundWithDetail => AgentServiceResult<T>.NotFoundWith(Code, Message),
                Failure.Conflict => WithCode ? AgentServiceResult<T>.ConflictWith(Code, Message) : new AgentServiceResult<T>(AgentServiceStatus.Conflict, default),
                Failure.Validation => AgentServiceResult<T>.Validation(Code, Message),
                _ => AgentServiceResult<T>.Validation(Keyed)
            };
        }

        public AgentServiceResult Plain()
        {
            if (Throws) throw new InvalidOperationException("boom");
            return Failure switch
            {
                Failure.NotFound => AgentServiceResult.NotFound,
                Failure.NotFoundWithDetail => AgentServiceResult.NotFoundWith(Code, Message),
                Failure.Conflict => WithCode ? AgentServiceResult.ConflictWith(Code, Message) : new AgentServiceResult(AgentServiceStatus.Conflict),
                Failure.Validation => AgentServiceResult.Validation(Code, Message),
                _ => AgentServiceResult.Validation(Keyed)
            };
        }

        private static readonly Dictionary<string, string[]> Keyed = new()
        {
            ["First"] = ["one"],
            ["Second"] = ["two"]
        };
    }

    private sealed class FailingThreads(ScriptedFailure s) : IAgentThreadService
    {
        public Task<AgentServiceResult<IReadOnlyList<ThreadDto>>> ListThreadsAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<IReadOnlyList<ThreadDto>>());
        public Task<AgentServiceResult<ThreadDto>> GetThreadAsync(string sessionId, string threadId, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<ThreadDto>());
        public Task<AgentServiceResult<ThreadDto>> CreateThreadAsync(string sessionId, CreateThreadRequest request, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<ThreadDto>());
        public Task<AgentServiceResult<ThreadForkResultDto>> ForkThreadAsync(string sessionId, string threadId, ForkThreadRequest request, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<ThreadForkResultDto>());
        public Task<AgentServiceResult<ThreadDto>> UpdateThreadAsync(string sessionId, string threadId, UpdateThreadRequest request, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<ThreadDto>());
        public Task<AgentServiceResult> DeleteThreadAsync(string sessionId, string threadId, bool recursive = false, CancellationToken cancellationToken = default) => Task.FromResult(s.Plain());
        public Task<AgentServiceResult<ThreadGraphDto>> GetThreadGraphAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<ThreadGraphDto>());
    }

    private sealed class FailingExecutions(ScriptedFailure s) : IAgentThreadExecutionService
    {
        public Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> ListExecutionsAsync(string sessionId, string threadId, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<IReadOnlyList<ThreadExecutionDto>>());
        public Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> QueryExecutionsAsync(string agentId, string? sessionId, int? limit, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<IReadOnlyList<ThreadExecutionDto>>());
        public Task<AgentServiceResult<ThreadExecutionDto>> GetExecutionAsync(string sessionId, string threadId, string threadExecutionId, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<ThreadExecutionDto>());
        public Task<AgentServiceResult<ThreadExecutionCancellationDto>> CancelExecutionAsync(string sessionId, string threadId, string threadExecutionId, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<ThreadExecutionCancellationDto>());
    }

    private sealed class FailingContent(ScriptedFailure s) : IAgentContentService
    {
        public Task<AgentServiceResult<ContentDto>> UploadContentAsync(string sessionId, string threadId, Stream content, string fileName, string? contentType, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<ContentDto>());
        public Task<AgentServiceResult<IReadOnlyList<ContentDto>>> ListContentAsync(string sessionId, string threadId, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<IReadOnlyList<ContentDto>>());
        public Task<AgentServiceResult<AgentContentDownload>> DownloadContentAsync(string sessionId, string threadId, string contentId, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<AgentContentDownload>());
        public Task<AgentServiceResult> DeleteContentAsync(string sessionId, string threadId, string contentId, CancellationToken cancellationToken = default) => Task.FromResult(s.Plain());
    }

    private sealed class FailingCapabilities(ScriptedFailure s) : IAgentCapabilityService
    {
        public Task<AgentServiceResult<AgentCapabilitiesDto>> GetCapabilitiesAsync(string agentId, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<AgentCapabilitiesDto>());
    }

    private sealed class FailingAgents(ScriptedFailure s) : IAgentDefinitionService
    {
        public Task<AgentServiceResult<AgentDefinitionDto>> CreateAgentAsync(CreateAgentRequest request, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<AgentDefinitionDto>());
        public Task<IReadOnlyList<AgentDefinitionDto>> ListAgentsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentDefinitionDto?> GetAgentAsync(string agentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<AgentDefinitionDto>> UpdateAgentAsync(string agentId, UpdateAgentRequest request, CancellationToken cancellationToken = default) => Task.FromResult(s.Of<AgentDefinitionDto>());
        public Task<AgentServiceResult> DeleteAgentAsync(string agentId, CancellationToken cancellationToken = default) => Task.FromResult(s.Plain());
    }
}
