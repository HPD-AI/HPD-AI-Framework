// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.AspNetCore;
using HPD.Agent.AspNetCore.Evaluations;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.TestInfrastructure;

/// <summary>
/// Test web application factory that registers an InMemoryEvaluationStore as IEvaluationStore,
/// enabling integration tests for the /evals endpoint group.
/// </summary>
public class EvalTestWebApplicationFactory : IDisposable
{
    private readonly bool _registerStores;
    private readonly IEvaluationStore? _storeOverride;
    private TestServer? _server;
    private HttpClient? _client;
    private readonly FakeChatClient _fakeChatClient = new();

    /// <summary>The in-memory evaluation store shared between all requests in this test instance.</summary>
    public InMemoryEvaluationStore Store { get; } = new InMemoryEvaluationStore();

    /// <summary>The in-memory dataset store shared between all requests in this test instance.</summary>
    public InMemoryDatasetStore DatasetStore { get; } = new InMemoryDatasetStore();

    public EvalTestWebApplicationFactory()
        : this(registerStores: true)
    {
    }

    internal EvalTestWebApplicationFactory(bool registerStores) =>
        _registerStores = registerStores;

    internal EvalTestWebApplicationFactory(IEvaluationStore store)
        : this(registerStores: true) =>
        _storeOverride = store;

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

    private void EnsureServer()
    {
        if (_server != null)
            return;

        var contentRoot = Path.Combine(Path.GetTempPath(), $"hpd-eval-tests-{Guid.NewGuid()}");
        Directory.CreateDirectory(contentRoot);

        var builder = new WebHostBuilder()
            .UseContentRoot(contentRoot)
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSingleton(_fakeChatClient);
                if (_registerStores)
                {
                    // Register the shared stores so non-guard evaluation tests can resolve them.
                    services.AddSingleton<IEvaluationStore>(_storeOverride ?? Store);
                    services.AddSingleton<IDatasetStore>(DatasetStore);
                }
                services.AddHPDAgentEvaluations();
                services.AddTestApplicationCompositions(_fakeChatClient).AddHPDAgentRuntime(
                    "test-agent",
                    runtime => runtime
                        .AddAgent("test-agent", TestAgentDefinitions.Create("test-agent"))
                        .WithSessionStore(new FileSessionStore(
                        Path.Combine(Path.GetTempPath(), $"hpd-eval-tests-{Guid.NewGuid()}"),
                        HPD.Agent.AspNetCore.Tests.TestEventApplication.Codec)));
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapGroup("").MapHPDAgent("test-agent");
                    endpoints.MapHPDAgentEvaluationApi();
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
