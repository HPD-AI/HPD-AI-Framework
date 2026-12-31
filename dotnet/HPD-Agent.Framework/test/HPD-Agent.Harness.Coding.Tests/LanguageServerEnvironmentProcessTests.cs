namespace HPD.Agent.ToolHarness.Coding.Tests;

using System.Text.Json.Nodes;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using HPDOS.ToolHarnesses.Middleware;

/// <summary>The harness and a language server that runs in an environment, and what the harness makes of one that fails.</summary>
public sealed class LanguageServerEnvironmentProcessTests
{
    private const string Pulls = """{"textDocumentSync":{"openClose":true,"change":1,"save":true},"diagnosticProvider":{}}""";
    private const string Pushes = """{"textDocumentSync":{"openClose":true,"change":1,"save":true}}""";
    private const string Error = """{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":1}},"severity":1,"message":"Wrong."}""";

    private static readonly string Root = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
    private static readonly string File = Path.Combine(Root, "a.fake");
    private static readonly string FileUri = new Uri(File).AbsoluteUri;

    [Fact]
    public async Task AServer_StartsThroughTheEnvironment()
    {
        var servers = FakeLanguageServer.ThatStarts(static (_, _, _) => { });
        var binding = Binding(servers);
        await using var client = Client(binding);

        await client.StartAsync(CancellationToken.None);

        client.IsRunning.Should().BeTrue();
        var process = servers.Started.Should().ContainSingle().Subject;
        process.Spec.Target.Should().Be(binding.ExecutionTarget);
        process.Spec.Command.FileName.Should().Be("/guest/bin/test-lsp");
        process.Spec.Isolation.Should().Be(binding.Isolation);
    }

    [Fact]
    public async Task AServer_IsNotToldAProcess_ThatItCannotSee()
    {
        var servers = FakeLanguageServer.ThatStarts(static (_, _, _) => { });
        await using var client = Client(Binding(servers));

        await client.StartAsync(CancellationToken.None);

        var parameters = servers.Started.Single().Messages.Single(static message => message.Method == "initialize").Message["params"]!.AsObject();
        parameters.ContainsKey("processId").Should().BeTrue("the protocol requires it");
        parameters["processId"].Should().BeNull();
    }

    [Fact]
    public async Task AServer_GetsAPlaceForItsCache_WhenTheUsualOneCannotBeWritten()
    {
        if (OperatingSystem.IsWindows())
            return; // the harness asks a shell, which only the other systems have
        var servers = new FakeLanguageServer(static (server, method, message) =>
        {
            if (method is "initialize" or "shutdown")
                server.Answer(message, method == "initialize" ? """{"capabilities":{}}""" : "null");
        }) { Prints = "/tmp/hpd-cache\n" };
        await using var client = Client(Binding(servers));

        await client.StartAsync(CancellationToken.None);

        servers.Started.Single().Spec.Command.Environment.Should()
            .Contain("XDG_CACHE_HOME", "/tmp/hpd-cache").And.Contain("GOCACHE", "/tmp/hpd-cache/go-build");
    }

    [Fact]
    public async Task AServer_ThatEndsAtItsStart_IsReportedWithWhatItSaid_AndNotLeftBehind()
    {
        var servers = new FakeLanguageServer(static (server, _, _) =>
        {
            server.Complain("Cannot find module 'typescript'");
            server.End(3);
        });
        await using var service = await ServiceAsync(servers);

        (await OpenAsync(service).AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Opened.Should().BeFalse();

        var status = (await service.GetStatusAsync()).Should().ContainSingle().Subject;
        status.Status.Should().Be(LanguageServerStatusKind.Unavailable);
        status.Message.Should().Contain("exit code 3").And.Contain("Cannot find module 'typescript'");
        servers.Started.Single().Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task AServer_ThatEndsLater_DoesNotFailTheEdit_IsReported_AndStartsAgainWithTheFile()
    {
        var servers = FakeLanguageServer.ThatStarts(static (_, _, _) => { }, Pushes);
        await using var service = await ServiceAsync(servers, lookAgainAfter: TimeSpan.FromMilliseconds(300));
        await OpenAsync(service);

        servers.Started.Single().Complain("out of memory");
        servers.Started.Single().End(137);
        await ChangeAsync(service, version: 1);
        var diagnostics = await AskAsync(service, version: 1);

        if (diagnostics.Count > 0) // it was still thought to run
        {
            diagnostics.Should().OnlyContain(static set => set.Partial);
            await ChangeAsync(service, version: 1);
        }
        var status = (await service.GetStatusAsync()).Should().ContainSingle().Subject;
        status.Status.Should().Be(LanguageServerStatusKind.Unavailable);
        status.Message.Should().Contain("exit code 137").And.Contain("out of memory");
        servers.Started.Should().ContainSingle("it is not started again at once");

        await Task.Delay(400);
        await ChangeAsync(service, version: 2);
        servers.Started.Should().HaveCount(2);
        servers.Started.Last().Messages.Should().ContainSingle(static message => message.Method == "textDocument/didOpen")
            .Which.Message["params"]!["textDocument"]!["text"]!.GetValue<string>().Should().Be("text 2");
    }

    [Fact]
    public async Task AServer_ThatRefusesWhileItIsBusy_IsAskedAgain()
    {
        var asked = 0;
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method != "textDocument/diagnostic")
                return;
            if (Interlocked.Increment(ref asked) < 3)
                server.Refuse(message, "The project is still being read.");
            else
                server.Answer(message, $$"""{"kind":"full","items":[{{Error}}]}""");
        }, Pulls);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        var diagnostics = await AskAsync(service, version: 0);

        diagnostics.SelectMany(static set => set.Diagnostics).Should().ContainSingle(static diagnostic => diagnostic.Message == "Wrong.");
    }

    [Fact]
    public async Task AServer_ThatDoesNotAnswerInTime_IsNamed_AndItsOldAnswerIsNotGiven()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                Publish(server, version: 0, Error);
        }, Pushes);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);
        (await AskAsync(service, version: 0)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();

        await ChangeAsync(service, version: 1);
        var diagnostics = await AskAsync(service, version: 1);

        diagnostics.Should().ContainSingle().Which.Should().Match<LanguageServerDiagnosticSet>(static set => set.Partial && set.Diagnostics.Count == 0);
        new LanguageServerDiagnosticFormatter().FormatMutationDiagnostics("a.fake", "EditFile", diagnostics, new LanguageServerFeedbackOptions())
            .Should().Contain("status=\"unfinished\"").And.Contain("errors in it may be missing here: fake.");
    }

    [Fact]
    public async Task AServer_ThatSaysItStillWorks_IsWaitedFor()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "initialized")
                server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"load","value":{"kind":"begin","title":"Reading the project"}}}""");
            if (method == "textDocument/didOpen")
                _ = Task.Run(async () =>
                {
                    Publish(server, version: 0, "");
                    await Task.Delay(3000); // longer than the request's own limit
                    Publish(server, version: 0, Error);
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"load","value":{"kind":"end"}}}""");
                });
        }, Pushes);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        var diagnostics = await AskAsync(service, version: 0);

        diagnostics.Should().ContainSingle().Which.Should().Match<LanguageServerDiagnosticSet>(static set => !set.Partial && set.Diagnostics.Count == 1);
    }

    private static void Publish(FakeLanguageServer.Running server, int version, string diagnostics) => server.Send(
        $$$"""{"jsonrpc":"2.0","method":"textDocument/publishDiagnostics","params":{"uri":"{{{FileUri}}}","version":{{{version}}},"diagnostics":[{{{diagnostics}}}]}}""");

    private static ValueTask<LanguageServerOpenResult> OpenAsync(LanguageServerService service) => service.OpenDocumentAsync(
        new LanguageServerDocumentOpenRequest { Path = File, Uri = FileUri, LanguageId = "fake", Text = "text 0", Version = 0 });

    private static async Task ChangeAsync(LanguageServerService service, int version) => await service.ChangeDocumentAsync(
        new LanguageServerDocumentChangeRequest { Path = File, Uri = FileUri, LanguageId = "fake", Text = $"text {version}", Version = version });

    private static ValueTask<IReadOnlyList<LanguageServerDiagnosticSet>> AskAsync(LanguageServerService service, int version) => service.GetDiagnosticsAsync(
        new LanguageServerDiagnosticRequest
        {
            Path = File, Uri = FileUri, Mode = LanguageServerDiagnosticMode.Document, DocumentVersion = version,
            StartedAt = DateTimeOffset.UtcNow, Timeout = TimeSpan.FromSeconds(2),
        });

    private static LanguageServerProtocolClient Client(RuntimeProcessExecutionBinding binding) => new(
        "test-lsp",
        "/workspace",
        new LanguageServerLaunchDescriptor { FileName = "/guest/bin/test-lsp", Arguments = ["--stdio"] },
        new LanguageServerOptions(),
        processExecution: binding);

    private static async Task<LanguageServerService> ServiceAsync(FakeLanguageServer servers, TimeSpan? lookAgainAfter = null)
    {
        var service = new LanguageServerService(new LanguageServerOptions
        {
            WorkspaceFolders = [Root],
            Servers = [new LanguageServerDefinition
            {
                Id = "fake",
                Extensions = [".fake"],
                LanguageIds = new Dictionary<string, string> { [".fake"] = "fake" },
                Provider = new FakeProvider(),
            }],
        }) { LookAgainAfter = lookAgainAfter ?? TimeSpan.FromMinutes(1) };
        await service.ConfigureRuntimeAsync(Binding(servers), TestRuntimeWorkspace.Create(Root, resolveLinks: false));
        return service;
    }

    private static RuntimeProcessExecutionBinding Binding(IProcessProvider processes) => new()
    {
        EnvironmentId = "test-environment",
        EnvironmentRevision = 7,
        ProcessProvider = processes,
        ExecutionTarget = new TargetHandle<ExecutionUnit>(
            new TargetRoute { Kind = new TargetKind("execution-unit"), Scope = new ResourceScope("test"), ProviderId = processes.ProviderId },
            TargetHandleLifetime.Lease,
            TargetHandleAuthority.Observe | TargetHandleAuthority.Control | TargetHandleAuthority.Invoke),
    };

    private sealed class FakeProvider : ILanguageServerProvider
    {
        public string ConfigurationIdentity => "fake:v1";

        public ValueTask<string?> ResolveRootAsync(LanguageServerRootContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<string?>(context.WorkspaceRoot);

        public ValueTask<LanguageServerLaunchDescriptor?> ResolveLaunchAsync(LanguageServerLaunchContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<LanguageServerLaunchDescriptor?>(new LanguageServerLaunchDescriptor { FileName = "/fake" });

        public ValueTask<LanguageServerInitialization> CreateInitializationAsync(LanguageServerInitializationContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new LanguageServerInitialization());
    }
}
