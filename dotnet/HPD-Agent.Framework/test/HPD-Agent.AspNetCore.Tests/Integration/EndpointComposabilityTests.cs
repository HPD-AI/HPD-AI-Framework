using HPD.Agent.Providers;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HPD.Agent;
using HPD.Agent.AspNetCore;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Middleware;
using HPD.Agent.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

public class EndpointComposabilityTests
{
    [Fact]
    public async Task CompositionEvents_ExposeTheAuthoritativeApplicationDigest()
    {
        using var server = CreateServer(
            services => services.AddTestApplicationCompositions().AddHPDAgentRuntime(runtime => runtime.AddAgent("default", new AgentConfig { Name = "default" })),
            endpoints => endpoints.MapHPDAgent());
        using var client = CreateClient(server);

        var catalog = await client.GetFromJsonAsync<EventCatalogDto>("/composition/events");

        catalog.Should().NotBeNull();
        catalog!.Digest.Should().Be(TestEventApplication.Composition.Digest);
        catalog.Events.Should().Contain(entry => entry.Discriminator == EventTypes.Content.TEXT_DELTA);
        (await client.GetAsync("/event-catalog")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/input-catalog")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task MapCompositionFalse_DoesNotMapCompositionRoutes()
    {
        using var server = CreateServer(
            services => services.AddTestApplicationCompositions().AddHPDAgentRuntime(runtime => runtime.AddAgent("default", new AgentConfig { Name = "default" })),
            endpoints => endpoints.MapHPDAgent(options => options.MapComposition = false));
        using var client = CreateClient(server);

        (await client.GetAsync("/composition/providers")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/agents")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task MapSessionsFalse_DoesNotMapBuiltInSessionRoutes_ButKeepsOtherGroups()
    {
        using var server = CreateServer(
            services => services.AddTestApplicationCompositions().AddHPDAgentRuntime(runtime => runtime.AddAgent("default", new AgentConfig { Name = "default" })),
            endpoints => endpoints.MapHPDAgent(options => options.MapSessions = false));
        using var client = CreateClient(server);

        var sessions = await client.GetAsync("/sessions");
        var agents = await client.GetAsync("/agents");

        sessions.StatusCode.Should().Be(HttpStatusCode.NotFound);
        agents.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ConfigureRoutes_AddsCustomRouteInsideAgentGroup()
    {
        using var server = CreateServer(
            services => services.AddTestApplicationCompositions().AddHPDAgentRuntime(runtime => runtime.AddAgent("default", new AgentConfig { Name = "default" })),
            endpoints => endpoints.MapHPDAgent(options =>
            {
                options.RoutePrefix = "/agent";
                options.MapSessions = false;
                options.ConfigureRoutes = group =>
                {
                    group.MapGet("/sessions/custom", () => Results.Ok("custom"));
                };
            }));
        using var client = CreateClient(server);

        var response = await client.GetAsync("/agent/sessions/custom");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("custom");
    }

    [Fact]
    public async Task CustomHostingServicesProvider_ChangesBuiltInDefaultRouteBehavior()
    {
        using var server = CreateServer(
            services =>
            {
                services.AddSingleton<IHPDAgentHostingServicesProvider, CustomHostingServicesProvider>();
                services.AddTestApplicationCompositions().AddHPDAgentRuntime(runtime => runtime.AddAgent("default", new AgentConfig { Name = "default" }));
            },
            endpoints => endpoints.MapHPDAgent(options =>
            {
                options.MapThreads = false;
                options.MapContent = false;
                options.MapStreaming = false;
                options.MapMiddlewareResponses = false;
                options.MapAgents = false;
            }));
        using var client = CreateClient(server);

        var response = await client.PostAsync("/sessions", null);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = await response.Content.ReadFromJsonAsync<SessionDto>();
        session!.Id.Should().Be("custom-session");
    }

    [Fact]
    public async Task DirectSessionServiceReplacement_DoesNotChangeBuiltInRouteBehavior()
    {
        using var server = CreateServer(
            services =>
            {
                services.AddSingleton<IAgentSessionService, CustomSessionService>();
                services.AddTestApplicationCompositions().AddHPDAgentRuntime(runtime => runtime.AddAgent("default", new AgentConfig { Name = "default" }));
            },
            endpoints => endpoints.MapHPDAgent(options =>
            {
                options.MapThreads = false;
                options.MapContent = false;
                options.MapStreaming = false;
                options.MapMiddlewareResponses = false;
                options.MapAgents = false;
            }));
        using var client = CreateClient(server);

        var response = await client.PostAsync("/sessions", null);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = await response.Content.ReadFromJsonAsync<SessionDto>();
        session!.Id.Should().NotBe("custom-session");
    }

    [Fact]
    public async Task CustomHostingServicesProvider_ChangesBuiltInNamedRouteBehavior()
    {
        using var server = CreateServer(
            services =>
            {
                services.AddSingleton<IHPDAgentHostingServicesProvider, CustomHostingServicesProvider>();
                services.AddTestApplicationCompositions().AddHPDAgentRuntime(
                    "named-agent",
                    runtime => runtime.AddAgent("named-agent", new AgentConfig { Name = "named-agent" }));
            },
            endpoints => endpoints.MapHPDAgent("named-agent", options =>
            {
                options.MapThreads = false;
                options.MapContent = false;
                options.MapStreaming = false;
                options.MapMiddlewareResponses = false;
                options.MapAgents = false;
            }));
        using var client = CreateClient(server);

        var response = await client.PostAsync("/sessions", null);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = await response.Content.ReadFromJsonAsync<SessionDto>();
        session!.Id.Should().Be("custom-session");
    }

    [Fact]
    public async Task NamedHosts_KeepSessionStoresAndRoutesIsolated()
    {
        using var server = CreateServer(
            services => services
                .AddTestApplicationCompositions()
                .AddHPDAgentRuntime("host-a", runtime => runtime.AddAgent("host-a", new AgentConfig { Name = "host-a" }))
                .AddHPDAgentRuntime("host-b", runtime => runtime.AddAgent("host-b", new AgentConfig { Name = "host-b" })),
            endpoints =>
            {
                endpoints.MapHPDAgent("host-a", options =>
                {
                    options.RoutePrefix = "/host-a";
                });
                endpoints.MapHPDAgent("host-b", options =>
                {
                    options.RoutePrefix = "/host-b";
                });
            });
        using var client = CreateClient(server);

        using var create = await client.PostAsync("/host-a/sessions", null);
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await create.Content.ReadFromJsonAsync<SessionDto>();

        var hostASessions = await client.GetFromJsonAsync<List<SessionDto>>("/host-a/sessions");
        var hostBSessions = await client.GetFromJsonAsync<List<SessionDto>>("/host-b/sessions");

        hostASessions.Should().ContainSingle(session => session.Id == created!.Id);
        hostBSessions.Should().BeEmpty();

        var hostASessionManager = server.Services.GetRequiredKeyedService<HPD.Agent.Hosting.Lifecycle.HPDAgentHost>("host-a").Runtime;
        var hostBSessionManager = server.Services.GetRequiredKeyedService<HPD.Agent.Hosting.Lifecycle.HPDAgentHost>("host-b").Runtime;
        hostASessionManager.Should().NotBeSameAs(hostBSessionManager);
    }

    private static TestServer CreateServer(
        Action<IServiceCollection> configureServices,
        Action<IEndpointRouteBuilder> configureEndpoints)
    {
        var builder = new WebHostBuilder()
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                configureServices(services);
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(configureEndpoints);
            });

        return new TestServer(builder);
    }

    private static HttpClient CreateClient(TestServer server)
    {
        var client = new HttpClient(server.CreateHandler())
        {
            BaseAddress = new Uri("http://localhost")
        };
        return client;
    }

    private sealed class CustomSessionService : IAgentSessionService
    {
        private static readonly SessionDto CustomSession = new(
            "custom-session",
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            new Dictionary<string, object> { ["source"] = "custom" });

        public Task<SessionDto> CreateSessionAsync(
            CreateSessionRequest? request = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(CustomSession);

        public Task<IReadOnlyList<SessionDto>> SearchSessionsAsync(
            SearchSessionsRequest? request = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SessionDto>>([CustomSession]);

        public Task<SessionDto?> GetSessionAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<SessionDto?>(sessionId == CustomSession.Id ? CustomSession : null);

        public Task<SessionDto?> UpdateSessionAsync(
            string sessionId,
            UpdateSessionRequest request,
            CancellationToken cancellationToken = default) =>
            GetSessionAsync(sessionId, cancellationToken);

        public Task<bool> DeleteSessionAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(sessionId == CustomSession.Id);
    }

    private sealed class CustomHostingServicesProvider : IHPDAgentHostingServicesProvider
    {
        private readonly HPDAgentHostingServices _services = new(
            new CustomSessionService(),
            new UnsupportedThreadService(),
            new UnsupportedThreadExecutionService(),
            new UnsupportedContentService(),
            new UnsupportedAgentDefinitionService(),
            new UnsupportedMiddlewareResponseService(),
            new UnsupportedStreamingService(),
            new UnsupportedCapabilityService(),
            new UnsupportedCompositionService(),
            new UnsupportedProviderAccountService());

        public HPDAgentHostingServices Get(string name) => _services;
    }

    private sealed class UnsupportedProviderAccountService : IProviderAccountManagementService
    {
        public IReadOnlyList<ProviderSignInMethodDto> ListSignInMethods() => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<ProviderAccountDto>> ListAccountsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public ValueTask<ProviderAuthorizationChallenge> BeginSignInAsync(ProviderAccountRequest account,
            ProviderAuthorizationFlow flow, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask CompleteBrowserSignInAsync(ProviderAccountRequest account, BrowserAuthorizationResponse response,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<ProviderDeviceAuthorizationStatus> AdvanceDeviceSignInAsync(ProviderAccountRequest account,
            string transactionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask CancelDeviceSignInAsync(ProviderAccountRequest account, string transactionId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<ProviderDisconnectResult> SignOutAsync(ProviderAccountRequest account,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UnsupportedCompositionService : IAgentCompositionService
    {
        public IReadOnlyList<ProviderDescriptorDto> ListProviders() => throw new NotSupportedException();
        public ValueTask<string?> GetSecretSourceAsync(string secretName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IReadOnlyList<ToolHarnessDescriptorDto> ListHarnesses() => throw new NotSupportedException();
        public IReadOnlyList<MiddlewareDescriptorDto> ListMiddleware() => throw new NotSupportedException();
        public EventCatalogDto GetEvents() => throw new NotSupportedException();
        public InputCatalogDto GetInputs() => throw new NotSupportedException();
    }

    private sealed class UnsupportedCapabilityService : IAgentCapabilityService
    {
        public Task<AgentServiceResult<AgentCapabilitiesDto>> GetCapabilitiesAsync(string agentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UnsupportedThreadService : IAgentThreadService
    {
        public Task<AgentServiceResult<IReadOnlyList<ThreadDto>>> ListThreadsAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<ThreadDto>> GetThreadAsync(string sessionId, string threadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<ThreadDto>> CreateThreadAsync(string sessionId, CreateThreadRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<ThreadForkResultDto>> ForkThreadAsync(string sessionId, string threadId, ForkThreadRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<ThreadDto>> UpdateThreadAsync(string sessionId, string threadId, UpdateThreadRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult> DeleteThreadAsync(string sessionId, string threadId, bool recursive = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<ThreadGraphDto>> GetThreadGraphAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UnsupportedThreadExecutionService : IAgentThreadExecutionService
    {
        public Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> ListExecutionsAsync(string sessionId, string threadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> QueryExecutionsAsync(string agentId, string? sessionId, int? limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<ThreadExecutionDto>> GetExecutionAsync(string sessionId, string threadId, string threadExecutionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<ThreadExecutionCancellationDto>> CancelExecutionAsync(string sessionId, string threadId, string threadExecutionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UnsupportedContentService : IAgentContentService
    {
        public Task<AgentServiceResult<ContentDto>> UploadContentAsync(string sessionId, string threadId, Stream content, string fileName, string? contentType, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<IReadOnlyList<ContentDto>>> ListContentAsync(string sessionId, string threadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<AgentContentDownload>> DownloadContentAsync(string sessionId, string threadId, string contentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult> DeleteContentAsync(string sessionId, string threadId, string contentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UnsupportedAgentDefinitionService : IAgentDefinitionService
    {
        public Task<AgentServiceResult<AgentDefinitionDto>> CreateAgentAsync(CreateAgentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AgentDefinitionDto>> ListAgentsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentDefinitionDto?> GetAgentAsync(string agentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<AgentDefinitionDto>> UpdateAgentAsync(string agentId, UpdateAgentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult> DeleteAgentAsync(string agentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UnsupportedMiddlewareResponseService : IAgentMiddlewareResponseService
    {
        public Task<AgentServiceResult<AgentRespondResult>> AnswerRequestAsync(string sessionId, string threadId, IAgentResponseEvent response, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UnsupportedStreamingService : IAgentStreamingService
    {
        public Task<AgentServiceResult<IThreadSetObservation>> ObserveThreadEventsAsync(ThreadKey anchor, AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(string sessionId, string threadId, AgentInputEvent input, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(ThreadKey anchor, AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentServiceResult<ThreadContextUsage>> EstimateContextUsageAsync(string sessionId, string threadId, AgentRunConfig? runConfig, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public AgentInputEvent ApplyRouteScope(AgentInputEvent input, string sessionId, string threadId, string? threadExecutionId = null) => throw new NotSupportedException();
    }
}
