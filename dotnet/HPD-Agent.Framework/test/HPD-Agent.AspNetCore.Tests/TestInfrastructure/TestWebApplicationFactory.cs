using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using HPD.Agent.AspNetCore;
using HPD.Agent.Providers;

namespace HPD.Agent.AspNetCore.Tests.TestInfrastructure;

/// <summary>
/// Test web application factory for integration testing HPD-Agent.AspNetCore endpoints.
/// Creates a minimal test server with the HPD-Agent API configured without relying on solution root detection.
/// </summary>
public class TestWebApplicationFactory : IDisposable
{
    private readonly Action<IServiceCollection>? _configureServices;
    private TestServer? _server;
    private HttpClient? _client;
    private readonly FakeChatClient _fakeChatClient = new();

    public TestWebApplicationFactory()
    {
    }

    internal TestWebApplicationFactory(Action<IServiceCollection> configureServices)
    {
        ArgumentNullException.ThrowIfNull(configureServices);
        _configureServices = configureServices;
    }

    internal TestWebApplicationFactory(HPD.Agent.Hosting.Lifecycle.HPDAgentHostTransportOptions transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    private readonly HPD.Agent.Hosting.Lifecycle.HPDAgentHostTransportOptions? _transport;

    internal TestWebApplicationFactory(Action<AgentRuntimeBuilder> configureAgent)
    {
        _configureAgent = configureAgent ?? throw new ArgumentNullException(nameof(configureAgent));
    }

    internal TestWebApplicationFactory(Action<AgentRuntimeBuilder> configureAgent, Action<IServiceCollection> configureServices)
        : this(configureAgent)
    {
        _configureServices = configureServices ?? throw new ArgumentNullException(nameof(configureServices));
    }

    private readonly Action<AgentRuntimeBuilder>? _configureAgent;

    /// <summary>
    /// Gets the shared FakeChatClient used by all agents in tests.
    /// Use this to queue responses before making requests.
    /// </summary>
    public FakeChatClient FakeChatClient => _fakeChatClient;

    public TestServer Server
    {
        get
        {
            EnsureServer();
            return _server!;
        }
    }

    public HttpClient CreateClient()
    {
        if (_client == null)
        {
            EnsureServer();
            _client = new HttpClient(_server!.CreateHandler());
            _client.BaseAddress = new Uri("http://localhost");
        }
        return _client;
    }

    public TestServer CreateServer()
    {
        EnsureServer();
        return _server!;
    }

    private void EnsureServer()
    {
        if (_server != null)
            return;

        var contentRoot = Path.Combine(Path.GetTempPath(), $"hpd-agent-tests-{Guid.NewGuid()}");
        Directory.CreateDirectory(contentRoot);

        var builder = new WebHostBuilder()
            .UseContentRoot(contentRoot)
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSingleton(_fakeChatClient);
                // Every agent in the runtime, including ones created over HTTP, resolves the "test"
                // provider to the shared FakeChatClient.
                services.AddTestApplicationCompositions(_fakeChatClient).AddHPDAgentRuntime(
                    "test-agent",
                    runtime =>
                    {
                        runtime.AddAgent(
                            "test-agent",
                            TestAgentDefinitions.Create("test-agent").WithCircuitBreaker(5),
                            isDefault: true);
                        // The files need not survive a power loss. The store otherwise flushes every streamed chunk to the
                        // disk, which takes minutes for a long reply on a disk with slow flushes.
                        var path = Path.Combine(Path.GetTempPath(), $"hpd-agent-tests-{Guid.NewGuid()}");
                        runtime
                            .WithSessionStore(new FileSessionStore(
                                path, TestEventApplication.Codec, new FileSessionStoreOptions(FlushToDiskOnCommit: false)))
                            .WithContentStore(new LocalFileContentStore(Path.Combine(path, "content")));
                        _configureAgent?.Invoke(runtime);
                    },
                    _transport);
                _configureServices?.Invoke(services);
            })
            .Configure(app =>
            {
                app.UseWebSockets();
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    // Map at root level (no prefix) for integration tests
                    endpoints.MapGroup("").MapHPDAgent("test-agent", options => options.MapProviderAccounts = true);
                    endpoints.MapAuthorizedHPDClientToolProviderConnection(
                        "/authorized-client-tool-providers/connect");
                });
            });

        _server = new TestServer(builder);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _server?.Dispose();
    }
}

/// <summary>The default agent every integration test host runs.</summary>
internal static class TestAgentDefinitions
{
    public static AgentConfig Create(string name) => new()
    {
        Name = name,
        MaxAgenticIterations = 50,
        Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
    };
}
