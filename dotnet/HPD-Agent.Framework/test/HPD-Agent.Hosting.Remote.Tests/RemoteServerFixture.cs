using HPD.Agent.AspNetCore.Tests;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Hosting.Remote.Tests;

/// <summary>
/// One in-memory HPD Agent server (ASP.NET <see cref="TestServer"/> running the AspNetCore tests' app) with both ways
/// to reach its runtime: <see cref="InProcess"/> is <see cref="HPDAgentHostingServices.Create"/> over the runtime
/// itself, <see cref="Remote"/> is <c>HPDAgentHostingServices.ConnectAsync</c> over HTTP to the same server. Anything
/// done through one is visible through the other, so a scenario can run against either and compare.
/// </summary>
public sealed class RemoteServerFixture : IAsyncLifetime
{
    private readonly Action<AgentRuntimeBuilder>? _configureAgent;
    private readonly Action<IServiceCollection>? _configureServices;
    private readonly Action<RemoteHostingOptions>? _configureRemote;
    private TestWebApplicationFactory? _factory;
    private HttpClient? _http;

    /// <summary>The default server: one default agent named <c>test-agent</c> answering through <see cref="FakeChatClient"/>.</summary>
    public RemoteServerFixture()
    {
    }

    /// <summary>A server with its runtime, services or remote connection further configured; call <see cref="InitializeAsync"/> to start it.</summary>
    internal RemoteServerFixture(
        Action<AgentRuntimeBuilder>? configureAgent = null,
        Action<IServiceCollection>? configureServices = null,
        Action<RemoteHostingOptions>? configureRemote = null)
    {
        _configureAgent = configureAgent;
        _configureServices = configureServices;
        _configureRemote = configureRemote;
    }

    /// <summary>The id of the server's default agent.</summary>
    public const string DefaultAgentId = "test-agent";

    /// <summary>The hosted runtime both bundles act on.</summary>
    public HPDAgentHost Host { get; private set; } = null!;

    /// <summary>The in-process services over <see cref="Host"/>.</summary>
    public HPDAgentHostingServices InProcess { get; private set; } = null!;

    /// <summary>The remote services over HTTP to the same server.</summary>
    public HPDAgentHostingServices Remote { get; private set; } = null!;

    /// <summary>The model every agent of the server answers through.</summary>
    public FakeChatClient FakeChatClient => _factory!.FakeChatClient;

    /// <summary>The test server, for raw HTTP and its service provider.</summary>
    public TestServer Server => _factory!.Server;

    /// <summary>The options the remote bundle was connected with.</summary>
    public RemoteHostingOptions RemoteOptions { get; private set; } = null!;

    /// <summary>Connects another remote bundle to the same server.</summary>
    public Task<HPDAgentHostingServices> ConnectAsync(Action<RemoteHostingOptions>? configure = null)
    {
        var options = NewOptions();
        configure?.Invoke(options);
        return HPDAgentHostingServices.ConnectAsync(new Uri("http://localhost/"), options);
    }

    public async Task InitializeAsync()
    {
        _factory = _configureAgent is null && _configureServices is null
            ? new TestWebApplicationFactory()
            : _configureAgent is null
                ? new TestWebApplicationFactory(_configureServices!)
                : _configureServices is null
                    ? new TestWebApplicationFactory(_configureAgent)
                    : new TestWebApplicationFactory(_configureAgent, _configureServices);
        var server = _factory.Server;
        Host = server.Services.GetRequiredService<HPDAgentHost>();
        InProcess = HPDAgentHostingServices.Create(Host);
        RemoteOptions = NewOptions();
        _configureRemote?.Invoke(RemoteOptions);
        Remote = await HPDAgentHostingServices.ConnectAsync(new Uri("http://localhost/"), RemoteOptions);
    }

    public Task DisposeAsync()
    {
        _http?.Dispose();
        _factory?.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Starts an execution on a thread through the in-process services; the model answers once
    /// <see cref="FakeChatClient"/> releases the response the caller queued.
    /// </summary>
    public async Task<string> StartExecutionAsync(string sessionId, string threadId, string text = "hello")
    {
        var input = InProcess.Streaming.ApplyRouteScope(
            new UserMessagesInputEvent { Messages = [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, text)] },
            sessionId,
            threadId);
        var submitted = await InProcess.Streaming.SubmitInputAsync(sessionId, threadId, input);
        if (submitted.Value?.Admission is not AgentAdmission.Started started)
            throw new InvalidOperationException($"The execution did not start: {submitted.Status} {submitted.ErrorMessage}.");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (FakeChatClient.CapturedRequests.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        return started.ThreadExecutionId;
    }

    /// <summary>Waits until no execution of the thread is running.</summary>
    public async Task WaitForIdleAsync(string sessionId, string threadId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var executions = await InProcess.ThreadExecutions.ListExecutionsAsync(sessionId, threadId);
            if (executions.Value!.All(execution => execution.FinishedAt is not null)) return;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Thread '{threadId}' still has a running execution.");
    }

    private RemoteHostingOptions NewOptions()
    {
        var server = _factory!.Server;
        _http ??= new HttpClient(server.CreateHandler()) { BaseAddress = new Uri("http://localhost/") };
        return new RemoteHostingOptions
        {
            HttpClient = _http,
            ProviderComposition = server.Services.GetRequiredService<ProviderComposition>(),
            EventComposition = TestEventApplication.Composition,
            InputComposition = AgentInputCompositionHost.ResolveDefault(),
            // A refused request is final; keep any retry of a transient one quick.
            Retry = new HpdAgentRetryOptions { MaxRetries = 1, InitialDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5) }
        };
    }
}
