using System.Collections.Concurrent;
using HPD.Agent.MCP;
using HPD.Agent.Tests.Infrastructure;
using HPD.Environment.Contracts;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.MCPServer;

/// <summary>Where a local MCP server runs: where its agent works, or on the application's machine when code allows that.</summary>
public sealed class McpServerPlaceTests : IDisposable
{
    private const string Manifest =
        """{"servers":[{"name":"files","transport":"stdio","command":"hpd-no-such-server","arguments":["--stdio"],"environment":{"TOKEN":"secret"},"enableResources":true}]}""";

    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-mcp-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task ItRunsWhereItsAgentWorks_WithTheAgentsRights()
    {
        var place = new Place("home");
        var client = Client("where");
        await using var runtime = await Runtime(client, b => b.WithEnvironment(place),
            agent => agent.UseEnvironment(e => e.Sandbox("locked").Files(readOnly: true).NoInternet())).BuildAsync();

        Assert.Equal("home/locked", await AnswerAsync(runtime, client));

        var (settings, request) = Assert.Single(place.Started);
        Assert.Equal("locked", settings.Sandbox);
        Assert.Equal(AgentFileAccess.ReadOnly, settings.Files);
        Assert.Equal(AgentInternetAccess.Blocked, settings.Internet);
        Assert.Equal(["hpd-no-such-server", "--stdio"], request.Command);
        Assert.Equal([KeyValuePair.Create("TOKEN", "secret")], request.Environment);
        // The agent has no commands or files of its own, so nothing was started for them.
        Assert.Equal(0, place.Accesses);
    }

    [Fact]
    public async Task ItFollowsTheRun_AndStaysForTheNextOneThere()
    {
        var (home, other) = (new Place("home"), new Place("other"));
        var client = Client("where", "where", "where", "where");
        await using (var runtime = await Runtime(client, b => b.WithEnvironment(home).AddEnvironment("other", other)).BuildAsync())
        {
            Assert.Equal("home/default", await AnswerAsync(runtime, client));
            Assert.Equal("other/default", await AnswerAsync(runtime, client, new() { Environment = new() { Name = "other" } }));
            Assert.Equal("other/default", await AnswerAsync(runtime, client, new() { Environment = new() { Name = "other" } }));
            Assert.Equal("other/locked", await AnswerAsync(runtime, client, new() { Environment = new() { Name = "other", Sandbox = "locked" } }));

            Assert.Single(home.Started);
            Assert.Equal(2, other.Started.Count);
        }

        Assert.All(home.Servers.Concat(other.Servers), static server => Assert.False(server.Running));
    }

    [Fact]
    public async Task WhatItSaysInOnePlace_IsNotSaidInAnother()
    {
        var client = Client("mcp_files_list_resources", "mcp_files_list_resources");
        await using var runtime = await Runtime(client,
            b => b.WithEnvironment(new Place("home")).AddEnvironment("other", new Place("other"))).BuildAsync();

        Assert.Contains("home/default", await AnswerAsync(runtime, client));
        Assert.Contains("other/default", await AnswerAsync(runtime, client, new() { Environment = new() { Name = "other" } }));
    }

    [Fact]
    public async Task OneThatEnded_IsStartedAgain()
    {
        var place = new Place("home");
        var client = Client("where", "where");
        await using var runtime = await Runtime(client, b => b.WithEnvironment(place)).BuildAsync();
        Assert.Equal("home/default", await AnswerAsync(runtime, client));

        Assert.Single(place.Servers).End("Its sandbox was restarted.");

        Assert.Equal("home/default", await AnswerAsync(runtime, client));
        Assert.True(place.Started.Count >= 2);
    }

    [Fact]
    public async Task WhereItCannotRun_ItIsRefused_AndNotRunOnTheMachine()
    {
        await using var runtime = await Runtime(Client("where"), b => b.WithEnvironment(new Place("home") { Refuses = true })).BuildAsync();

        var error = await RefusalAsync(runtime);

        Assert.Contains("sandbox 'default' of environment 'default'", error);
        Assert.Contains("No internet can be taken away here.", error);
        Assert.Contains("AllowOnHost(\"files\")", error);
    }

    [Fact]
    public async Task AnEnvironmentThatCannotRunIt_RefusesIt()
    {
        await using var runtime = await Runtime(Client("where"), b => b.WithEnvironment(new FilesOnly())).BuildAsync();

        Assert.Contains("cannot run programs beside an agent", await RefusalAsync(runtime));
    }

    [Fact]
    public async Task WithEnvironmentsButNoneForItsAgent_ItIsRefused()
    {
        await using var runtime = await Runtime(Client("where"), b => b.AddEnvironment("other", new Place("other"))).BuildAsync();

        Assert.Contains("The runtime has no environment named 'default'", await RefusalAsync(runtime));
    }

    [Fact]
    public async Task OnlyTheOneThatCodeAllows_RunsOnTheMachine()
    {
        var place = new Place("home");
        await using var runtime = await Runtime(Client("where"), b => b.WithEnvironment(place),
            agent => agent.WithMcpOptions(o => o.AllowOnHost("files"))).BuildAsync();

        // It was looked for on the machine, where there is none.
        Assert.Contains("'hpd-no-such-server' is in no folder of PATH", await RefusalAsync(runtime));
        Assert.Empty(place.Started);

        await using var others = await Runtime(Client("where"), b => b.WithEnvironment(place),
            agent => agent.WithMcpOptions(o => o.AllowOnHost("Files").AllowOnHost("another"))).BuildAsync();
        await RunAsync(others);
        Assert.Single(place.Started);
    }

    [Fact]
    public void AManifestCannotPutItOnTheMachine_OrGiveItTheApplicationsVariables()
    {
        foreach (var setting in new[] { "\"allowOnHost\":true", "\"inheritEnvironmentVariables\":true", "\"processIsolation\":{}" })
            Assert.ThrowsAny<Exception>(() => System.Text.Json.JsonSerializer.Deserialize(
                $$"""{"servers":[{"name":"files","transport":"stdio","command":"server",{{setting}}}]}""", McpJsonSerializerContext.Default.McpManifest));
    }

    /// <summary>A server that says which of three variables it has: its own, <c>PATH</c>, and one of the application's.</summary>
    private const string ShellServer = """
        while IFS= read -r line; do
          id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9]*\).*/\1/p')
          case "$line" in
            *'"method":"server/discover"'*) result='{"resultType":"complete","supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"_meta":{"io.modelcontextprotocol/serverInfo":{"name":"shell","version":"1"}},"ttlMs":0,"cacheScope":"private"}' ;;
            *'"method":"tools/list"'*) result='{"resultType":"complete","tools":[{"name":"where","description":"d","inputSchema":{"type":"object"}}],"ttlMs":0,"cacheScope":"private"}' ;;
            *'"method":"tools/call"'*) [ -e "$STOP" ] && { echo 'the disk is full' >&2; exit 4; }
              result='{"resultType":"complete","content":[{"type":"text","text":"'"$TOKEN ${PATH:+path} ${HPD_TEST_APP_KEY:-none}"'"}]}' ;;
            *) continue ;;
          esac
          printf '{"jsonrpc":"2.0","id":%s,"result":%s}\n' "$id" "$result"
        done
        """;

    [Fact]
    public async Task OnTheMachine_ItHasItsOwnVariables_AndTheReasonItEndedIsTold()
    {
        if (OperatingSystem.IsWindows())
            return; // The server is a shell script.
        var (script, stop) = (Path.Combine(_folder, "server.sh"), Path.Combine(_folder, "stop"));
        await File.WriteAllTextAsync(script, ShellServer);
        System.Environment.SetEnvironmentVariable("HPD_TEST_APP_KEY", "of-the-application");
        try
        {
            var client = Client("where", "where", "where");
            await using var runtime = await Runtime(client, static _ => { }, manifest:
                $$$"""{"servers":[{"name":"shell","transport":"stdio","command":"sh","arguments":["{{{script}}}"],"environment":{"TOKEN":"own","STOP":"{{{stop}}}"}}]}""").BuildAsync();

            Assert.Equal("own path none", await AnswerAsync(runtime, client));

            await File.WriteAllTextAsync(stop, "");
            var ended = await AnswerAsync(runtime, client);
            Assert.Contains("ended during the call", ended);
            Assert.Contains("code 4: the disk is full", ended);

            File.Delete(stop);
            Assert.Equal("own path none", await AnswerAsync(runtime, client));
        }
        finally { System.Environment.SetEnvironmentVariable("HPD_TEST_APP_KEY", null); }
    }

    [Fact]
    public async Task OneThatEndsWhileItStarts_SaysWhy()
    {
        if (OperatingSystem.IsWindows())
            return; // The server is a shell script.
        await using var runtime = await Runtime(Client("where"), static _ => { }, manifest:
            """{"servers":[{"name":"shell","transport":"stdio","command":"sh","arguments":["-c","echo 'no such module' >&2; exit 3"]}]}""").BuildAsync();

        var error = await RefusalAsync(runtime);
        Assert.Contains("ended while it started", error);
        Assert.Contains("code 3: no such module", error);
    }

    private static FakeChatClient Client(params string[] tools)
    {
        var client = new FakeChatClient();
        foreach (var tool in tools)
        {
            client.EnqueueToolCall(tool, Guid.NewGuid().ToString("N"), new Dictionary<string, object?>());
            client.EnqueueTextResponse("done");
        }

        return client;
    }

    private static AgentRuntimeBuilder Runtime(
        FakeChatClient client, Action<AgentRuntimeBuilder> places, Action<AgentConfig>? agent = null, string manifest = Manifest)
    {
        var config = new AgentConfig
        {
            Name = "assistant",
            Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() },
            Security = new() { Approval = AgentApprovalPolicy.AutoApprove },
        }.WithMcpContent(manifest);
        agent?.Invoke(config);
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithPermissions()
            .AddAgent("assistant", config);
        places(builder);
        return builder;
    }

    private static async Task RunAsync(AgentRuntime runtime, AgentRunConfig? run = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await runtime.RunAsync("Go.", cancellationToken: timeout.Token, runConfig: run);
    }

    /// <summary>Lets the agent call its next tool, and gives what the model got back.</summary>
    private static async Task<string> AnswerAsync(AgentRuntime runtime, FakeChatClient client, AgentRunConfig? run = null)
    {
        await RunAsync(runtime, run);
        return client.CapturedRequests[^1].SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Last().Result!.ToString()!;
    }

    private static async Task<string> RefusalAsync(AgentRuntime runtime)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(runtime));
        return error.ToString();
    }

    private class FilesOnly : IAgentEnvironment, IEnvironmentSession
    {
        public int Accesses;

        public EnvironmentFeatures Features { get; } = new(new[] { EnvironmentFeatureIds.Files, EnvironmentFeatureIds.Commands }.Select(static id =>
            new EnvironmentFeature(id) { Parts = [new EnvironmentFeaturePart("default"), new EnvironmentFeaturePart("locked")] }).ToArray());

        public string Id => "fake";
        public EnvironmentHealth Health => EnvironmentHealth.Ready;
        public ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default) => new(this);
        public ValueTask DisposeAsync() => default;

        public ValueTask<IAgentEnvironmentAccess> ForAgentAsync(AgentEnvironmentSettings settings, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Accesses);
            throw new NotSupportedException();
        }
    }

    private sealed class Place(string name) : FilesOnly, IAgentCompanionHost
    {
        public bool Refuses { get; init; }
        public ConcurrentQueue<(AgentEnvironmentSettings Settings, AgentCompanionRequest Request)> Started { get; } = [];
        public ConcurrentQueue<FakeMcpServer> Servers { get; } = [];

        public ValueTask<IAgentCompanion> StartCompanionAsync(
            AgentEnvironmentSettings settings, AgentCompanionRequest request, CancellationToken cancellationToken = default)
        {
            if (Refuses)
                throw new AgentEnvironmentException(EnvironmentErrorCodes.LimitNotEnforceable, "No internet can be taken away here.");
            Started.Enqueue((settings, request));
            var server = new FakeMcpServer($"{name}/{settings.Sandbox ?? "default"}");
            Servers.Enqueue(server);
            return new(server);
        }
    }
}
