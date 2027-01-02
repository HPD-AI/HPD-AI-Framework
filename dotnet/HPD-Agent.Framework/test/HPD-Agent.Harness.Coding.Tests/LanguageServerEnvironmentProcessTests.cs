namespace HPD.Agent.ToolHarness.Coding.Tests;

using System.Text.Json.Nodes;
using HPD.Agent.Harness.Coding.Tests;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using HPDOS.ToolHarnesses.Middleware;
using HPDOS.ToolHarnesses.Middleware.Generated;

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
        process.Spec.Target.Should().Be(binding.Commands.Target);
        process.Spec.Command.FileName.Should().Be("/guest/bin/test-lsp");
        process.Spec.Isolation.Should().Be(binding.Commands.Isolation);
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

    [Theory]
    [InlineData(LanguageServerTraits.None, true)]
    [InlineData(LanguageServerTraits.KeepsPartsInCache, false)]
    public async Task AServer_GetsAPlaceForItsCache_WhenTheUsualOneCannotBeWritten_UnlessItHasPartsThere(LanguageServerTraits traits, bool given)
    {
        if (OperatingSystem.IsWindows())
            return; // the harness asks a shell, which only the other systems have
        var servers = new FakeLanguageServer(static (server, method, message) =>
        {
            if (method is "initialize" or "shutdown")
                server.Answer(message, method == "initialize" ? """{"capabilities":{}}""" : "null");
        }) { Prints = "/tmp/hpd-cache\n" };
        await using var client = Client(Binding(servers), traits);

        await client.StartAsync(CancellationToken.None);

        var environment = servers.Started.Single().Spec.Command.Environment;
        environment.ContainsKey("XDG_CACHE_HOME").Should().Be(given);
        if (given)
            environment.Should().Contain("XDG_CACHE_HOME", "/tmp/hpd-cache").And.Contain("GOCACHE", "/tmp/hpd-cache/go-build")
                .And.Contain("ANALYZER_STATE_LOCATION_OVERRIDE", "/tmp/hpd-cache/dart");
    }

    [Theory]
    [InlineData("build", null)]
    [InlineData("build_error", "The packages are missing.")]
    public async Task AServer_ThatTellsOfItsBuilds_IsWaitedForUntilTheBuildIsOver(string ends, string? trouble)
    {
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method != "textDocument/didChange")
                return;
            Publish(server, version: 1, "");
            server.Send("""{"jsonrpc":"2.0","method":"window/logMessage","params":{"type":3,"message":"Starting build with MIX_ENV: test"}}""");
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                server.Send($$$$"""{"jsonrpc":"2.0","method":"telemetry/event","params":{"name":"{{{{ends}}}}","properties":{"elixir_ls.build_error":"{{{{trouble}}}}"}}}""");
                if (trouble is null)
                    Publish(server, version: 1, Error);
            });
        }, Pushes);
        await using var service = await ServiceAsync(servers, traits: LanguageServerTraits.TellsOfItsBuilds);
        await OpenAsync(service);
        await ChangeAsync(service, version: 1);

        var diagnostics = await AskAsync(service, version: 1);

        diagnostics.Should().NotContain(static set => set.Partial);
        diagnostics.SelectMany(static set => set.Diagnostics).Should().HaveCount(trouble is null ? 1 : 0);
        diagnostics.Should().OnlyContain(set => set.Trouble == trouble);
    }

    [Fact]
    public async Task AServer_ThatPausesWhileItLoads_IsNotTakenAsDoneInAPause()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method != "textDocument/didOpen")
                return;
            Publish(server, version: 0, "");
            _ = Task.Run(async () =>
            {
                await Task.Delay(3500);
                Publish(server, version: 0, Error);
            });
        }, Pushes);
        await using var service = await ServiceAsync(servers, traits: LanguageServerTraits.PausesWhileItLoads);
        await OpenAsync(service);

        (await AskAsync(service, version: 0)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();
    }

    public static TheoryData<string> DeclaredServers => [.. new GeneratedLanguageServerRegistryProvider().GetAll().Select(static server => server.Id)];

    [Theory]
    [MemberData(nameof(DeclaredServers))]
    public async Task ADeclaredServer_ThatIsNotInstalled_IsReportedWithWhatIsMissing(string server)
    {
        var example = RealTools.Load<RealLanguageServerTests.Case>("language-servers.json")[server];
        var project = Directory.CreateTempSubdirectory("hpd-language-");
        try
        {
            foreach (var (name, text) in example.Files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(project.FullName, name))!);
                await System.IO.File.WriteAllTextAsync(Path.Combine(project.FullName, name), text);
            }
            Directory.CreateDirectory(Path.Combine(project.FullName, ".git"));
            var servers = new FakeLanguageServer(static (_, _, _) => { });
            await using var service = new LanguageServerService(new LanguageServerOptions
            {
                EnabledServers = new HashSet<string> { server },
                WorkspaceFolders = [project.FullName],
                Servers = [new GeneratedLanguageServerRegistryProvider().GetAll().Single(definition => definition.Id == server)],
            });
            await service.ConfigureRuntimeAsync(Binding(servers), TestRuntimeWorkspace.Create(project.FullName, resolveLinks: false));
            var file = Path.Combine(project.FullName, example.File);

            var opened = await service.OpenDocumentAsync(new LanguageServerDocumentOpenRequest
            {
                Path = file, Uri = new Uri(file).AbsoluteUri, LanguageId = "any", Text = example.Files[example.File], Version = 1,
            });

            opened.Opened.Should().BeFalse();
            servers.Started.Should().BeEmpty();
            (await service.GetStatusAsync()).Should().ContainSingle(status => status.ServerId == server).Which.Message.Should()
                .MatchRegex($"'{System.Text.RegularExpressions.Regex.Escape(example.Program)}' is neither in the project|does not have the package");
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ALongComplaint_KeepsItsBeginning_AndItsEnd()
    {
        var servers = new FakeLanguageServer(static (server, _, _) =>
        {
            server.Complain("cannot load such file -- racc");
            for (int i = 0; i < 100; i++)
                server.Complain($"\n\tfrom kernel_require.rb:{i}:in 'require'");
            server.Complain("\nlast words");
            server.End(1);
        });
        await using var service = await ServiceAsync(servers);

        await OpenAsync(service).AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        var message = (await service.GetStatusAsync()).Should().ContainSingle().Subject.Message;
        message.Should().Contain("cannot load such file -- racc").And.Contain("[…]").And.EndWith("last words");
        message!.Length.Should().BeLessThan(1300);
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

    [Theory]
    [InlineData(LanguageServerTraits.TellsWhenItCannotCheck, "window/logMessage", 1, "Could not load the project.")]
    [InlineData(LanguageServerTraits.TellsWhenItCannotCheck, "window/showMessage", 1, "Could not load the project.")]
    [InlineData(LanguageServerTraits.TellsWhenItCannotCheck, "window/logMessage", 2, null)]
    [InlineData(LanguageServerTraits.None, "window/logMessage", 1, null)]
    [InlineData(LanguageServerTraits.ShowsTroubleAsWork, "window/showMessage", 1, "Could not load the project.")]
    [InlineData(LanguageServerTraits.ShowsTroubleAsWork, "window/logMessage", 1, null)]
    public async Task AServer_ThatTellsWhenItCannotCheck_IsQuoted(LanguageServerTraits traits, string method, int type, string? trouble)
    {
        var servers = FakeLanguageServer.ThatStarts((server, asked, message) =>
        {
            if (asked != "textDocument/didOpen")
                return;
            server.Send($$$"""{"jsonrpc":"2.0","method":"{{{method}}}","params":{"type":{{{type}}},"message":"Could not load the project."}}""");
            Publish(server, version: 0, "");
        }, Pushes);
        await using var service = await ServiceAsync(servers, traits: traits);
        await OpenAsync(service);

        (await AskAsync(service, version: 0)).Should().ContainSingle().Which.Trouble.Should().Be(trouble);
    }

    [Theory]
    [InlineData(""" "message":"go.mod:5: unknown directive", """, "go.mod:5: unknown directive")]
    [InlineData("", "Error loading workspace")]
    public async Task AServer_ThatShowsTroubleAsWork_IsQuotedUntilThatEnds_AndNotWaitedFor(string message, string trouble)
    {
        var servers = FakeLanguageServer.ThatStarts((server, method, _) =>
        {
            if (method == "textDocument/didOpen")
                server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"t","value":{"kind":"begin",""" + message + """ "title":"Error loading workspace"}}}""");
            if (method == "textDocument/didChange")
                server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"t","value":{"kind":"end"}}}""");
            if (method is "textDocument/didOpen" or "textDocument/didChange")
                Publish(server, version: method == "textDocument/didOpen" ? 0 : 1, "");
        }, Pushes);
        await using var service = await ServiceAsync(servers, traits: LanguageServerTraits.ShowsTroubleAsWork);
        await OpenAsync(service);

        (await AskAsync(service, version: 0)).Should().ContainSingle().Which.Should()
            .Match<LanguageServerDiagnosticSet>(set => !set.Partial && set.Trouble == trouble);

        await ChangeAsync(service, version: 1);
        (await AskAsync(service, version: 1)).Should().ContainSingle().Which.Trouble.Should().BeNull();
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

    [Fact]
    public async Task AServer_ThatNeedsLongForItsFirstAnswer_IsWaitedFor_ButNotEveryTime()
    {
        DateTimeOffset? asked = null;
        bool silent = false, answered = false;
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method != "textDocument/diagnostic" || silent)
                return;
            asked ??= DateTimeOffset.UtcNow;
            if (DateTimeOffset.UtcNow - asked <= TimeSpan.FromSeconds(6))
                return;
            server.Answer(message, """{"kind":"full","items":[]}""");
            answered = true;
        }, """{"textDocumentSync":{"openClose":true,"change":1},"diagnosticProvider":{}}""");
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        (await AskAsync(service, version: 0)).Should().ContainSingle().Which.Partial.Should().BeFalse();
        answered.Should().BeTrue();

        silent = true;
        await ChangeAsync(service, version: 1);
        var wait = System.Diagnostics.Stopwatch.StartNew();
        (await AskAsync(service, version: 1)).Should().Contain(static set => set.Partial);
        wait.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("""{"identifier":"types"}""", "types")]
    public async Task AServer_IsAskedUnderTheNameItGave_AndWithoutOneWhenItGaveNone(string provider, string? name)
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "textDocument/diagnostic")
                server.Answer(message, """{"kind":"full","items":[]}""");
        }, $$"""{"textDocumentSync":{"openClose":true,"change":1},"diagnosticProvider":{{provider}}}""");
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        await AskAsync(service, version: 0);

        var asked = servers.Started.Single().Messages.First(static message => message.Method == "textDocument/diagnostic").Message["params"]!.AsObject();
        asked.ContainsKey("identifier").Should().Be(name is not null, "null is not allowed");
        asked["identifier"]?.GetValue<string>().Should().Be(name);
    }

    [Fact]
    public async Task AServer_ThatNamesTheFilesItWatches_IsAnsweredNull_AndHearsOnlyOfThose()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, _) =>
        {
            if (method == "initialized")
                server.Send("""{"jsonrpc":"2.0","id":7,"method":"client/registerCapability","params":{"registrations":[{"id":"w","method":"workspace/didChangeWatchedFiles","registerOptions":{"watchers":[{"globPattern":"**/b.fake"}]}}]}}""");
        }, Pushes);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);
        var server = servers.Started.Single();
        for (var i = 0; i < 100 && server.Answers.IsEmpty; i++)
            await Task.Delay(20);

        foreach (var path in new[] { File, Path.Combine(Root, "b.fake") })
            await service.NotifyWatchedFileChangedAsync(new LanguageServerWatchedFileChangeRequest
            {
                Path = path, Uri = new Uri(path).AbsoluteUri, Kind = LanguageServerWatchedFileChangeKind.Changed
            });

        server.Answers.Should().ContainSingle().Which.AsObject().Should().ContainKey("result").WhoseValue.Should().BeNull();
        server.Messages.Where(static message => message.Method == "workspace/didChangeWatchedFiles").Should().ContainSingle()
            .Which.Message.ToJsonString().Should().Contain("b.fake");
    }

    [Fact]
    public async Task AServer_ThatLosesAQuestion_IsAskedAgain()
    {
        var asked = 0;
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method == "textDocument/diagnostic" && Interlocked.Increment(ref asked) > 1)
                server.Answer(message, $$"""{"kind":"full","items":[{{Error}}]}""");
        }, Pulls);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        var diagnostics = await service.GetDiagnosticsAsync(Question(version: 0) with { RequestTimeout = TimeSpan.FromMilliseconds(200) });

        diagnostics.SelectMany(static set => set.Diagnostics).Should().ContainSingle();
    }

    [Fact]
    public async Task AServer_ThatBeginsItsNextWorkAfterAMoment_IsWaitedForTheFirstTime()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                _ = Task.Run(async () =>
                {
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"read","value":{"kind":"begin","title":"Reading"}}}""");
                    Publish(server, version: 0, "");
                    await Task.Delay(300);
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"read","value":{"kind":"end"}}}""");
                    await Task.Delay(1300);
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"check","value":{"kind":"begin","title":"Checking"}}}""");
                    await Task.Delay(1000);
                    Publish(server, version: 0, Error);
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"check","value":{"kind":"end"}}}""");
                });
        }, Pushes);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        var diagnostics = await service.GetDiagnosticsAsync(Question(version: 0) with { Timeout = TimeSpan.FromSeconds(5) });

        diagnostics.SelectMany(static set => set.Diagnostics).Should().ContainSingle();
    }

    [Fact]
    public async Task AServer_ThatWorksLongerThanTheLimit_HasTimeAfterwards_ToSayWhatItFound()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                _ = Task.Run(async () =>
                {
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"read","value":{"kind":"begin","title":"Reading"}}}""");
                    Publish(server, version: 0, "");
                    await Task.Delay(2500); // longer than the request's own limit
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"read","value":{"kind":"end"}}}""");
                    await Task.Delay(500);
                    Publish(server, version: 0, Error);
                });
        }, Pushes);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        (await AskAsync(service, version: 0)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();
    }

    [Fact]
    public async Task AServer_ThatDoesNotAnswerTheLastQuestion_IsNotTakenAtItsWordFromBefore()
    {
        var asked = 0;
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method != "textDocument/diagnostic" || Interlocked.Increment(ref asked) > 1)
                return;
            server.Answer(message, """{"kind":"full","items":[]}""");
            server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"read","value":{"kind":"begin","title":"Reading"}}}""");
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"read","value":{"kind":"end"}}}""");
            });
        }, Pulls);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        var diagnostics = await service.GetDiagnosticsAsync(Question(version: 0) with { RequestTimeout = TimeSpan.FromMilliseconds(2100) });

        diagnostics.Should().Contain(static set => set.Partial);
    }

    [Fact]
    public async Task AServer_ThatAnsweredWhileItReadTheProject_IsAskedAgainWhenItIsDone()
    {
        var read = false;
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                _ = Task.Run(async () =>
                {
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"read","value":{"kind":"begin","title":"Reading"}}}""");
                    await Task.Delay(500);
                    read = true;
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"read","value":{"kind":"end"}}}""");
                });
            if (method == "textDocument/diagnostic")
                server.Answer(message, read ? $$"""{"kind":"full","items":[{{Error}}]}""" : """{"kind":"full","items":[]}""");
        }, Pulls);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        (await AskAsync(service, version: 0)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();
    }

    [Fact]
    public async Task AServer_ThatAppliesChangesLate_IsAskedWhenItHas()
    {
        var applied = Task.CompletedTask;
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method == "textDocument/didChange")
                applied = Task.Delay(300);
            if (method == "$/applied")
                _ = applied.ContinueWith(_ => server.Send($$$"""{"jsonrpc":"2.0","id":{{{message["id"]}}},"error":{"code":-32601,"message":"Method not found"}}"""), TaskScheduler.Default);
            if (method == "textDocument/diagnostic")
                server.Answer(message, applied.IsCompleted ? $$"""{"kind":"full","items":[{{Error}}]}""" : """{"kind":"full","items":[]}""");
        }, Pulls);
        await using var service = await ServiceAsync(servers, traits: LanguageServerTraits.AppliesChangesLate);
        await OpenAsync(service);

        await ChangeAsync(service, version: 1);

        (await AskAsync(service, version: 1)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();
    }

    [Fact]
    public async Task AServer_ForWhichEveryQuestionIsWork_IsNotAskedWithoutEnd()
    {
        var asked = 0;
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method != "textDocument/diagnostic")
                return;
            var token = "ask" + ++asked;
            server.Send($$$$"""{"jsonrpc":"2.0","id":{{{{asked + 1000}}}},"method":"window/workDoneProgress/create","params":{"token":"{{{{token}}}}"}}""");
            server.Answer(message, """{"kind":"full","items":[]}""");
            server.Send($$$$"""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"{{{{token}}}}","value":{"kind":"begin","title":""}}}""");
            server.Send($$$$"""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"{{{{token}}}}","value":{"kind":"end"}}}""");
        }, Pulls);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        (await AskAsync(service, version: 0)).Should().OnlyContain(static set => !set.Partial && set.Diagnostics.Count == 0);

        asked.Should().BeLessThanOrEqualTo(2);
    }

    [Theory]
    [InlineData(false, 1000)] // it says no version, and sent the old error before it saw the change
    [InlineData(true, 500)] // it sends the old error again for the new version, until it has read that
    public async Task AnOldError_ThatComesAfterTheFix_IsNotReportedForTheNewText(bool versions, int until)
    {
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300);
                    Say(server, 0, Error);
                });
            if (method == "textDocument/didChange")
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100);
                    Say(server, 1, Error);
                    await Task.Delay(until);
                    Say(server, 1, "");
                });
        }, Pushes);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);
        (await AskAsync(service, version: 0)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();

        await ChangeAsync(service, version: 1);

        (await AskAsync(service, version: 1)).Should().ContainSingle().Which.Should().Match<LanguageServerDiagnosticSet>(static set => !set.Partial && set.Diagnostics.Count == 0);

        void Say(FakeLanguageServer.Running server, int version, string diagnostics)
        {
            if (versions)
                Publish(server, version, diagnostics);
            else
                server.Send($$$"""{"jsonrpc":"2.0","method":"textDocument/publishDiagnostics","params":{"uri":"{{{FileUri}}}","diagnostics":[{{{diagnostics}}}]}}""");
        }
    }

    [Fact]
    public async Task AServer_ThatRepeatsWhatItKnew_IsWaitedForWhatIsNew()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                Publish(server, version: 0, Error);
            if (method == "textDocument/didChange")
                _ = Task.Run(async () =>
                {
                    Publish(server, version: 1, Error);
                    await Task.Delay(700); // its compiler
                    Publish(server, version: 1, "");
                });
        }, Pushes);
        await using var service = await ServiceAsync(servers, traits: LanguageServerTraits.RepeatsOldDiagnostics);
        await OpenAsync(service);
        (await AskAsync(service, version: 0)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();

        await ChangeAsync(service, version: 1);

        (await AskAsync(service, version: 1)).Should().ContainSingle().Which.Should().Match<LanguageServerDiagnosticSet>(static set => !set.Partial && set.Diagnostics.Count == 0);
    }

    [Fact]
    public async Task AServer_ThatRepeatsWhatItKnew_IsHeard_WhenItSaysWhatIsNewTwice()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                Publish(server, version: 0, Error);
            if (method != "textDocument/didChange")
                return;
            Publish(server, version: 1, Error);
            Publish(server, version: 1, "");
            Publish(server, version: 1, "");
        }, Pushes);
        await using var service = await ServiceAsync(servers, traits: LanguageServerTraits.RepeatsOldDiagnostics);
        await OpenAsync(service);
        await AskAsync(service, version: 0);

        await ChangeAsync(service, version: 1);

        (await AskAsync(service, version: 1)).Should().ContainSingle().Which.Partial.Should().BeFalse();
    }

    [Fact]
    public async Task AServer_ThatRepeatsWhatItKnew_IsHeard_WhenTheErrorIsStillThere()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                Publish(server, version: 0, Error);
            if (method != "textDocument/didChange")
                return;
            Publish(server, version: 1, Error);
            _ = Task.Run(async () =>
            {
                await Task.Delay(600);
                Publish(server, version: 1, Error);
            });
        }, Pushes);
        await using var service = await ServiceAsync(servers, traits: LanguageServerTraits.RepeatsOldDiagnostics);
        await OpenAsync(service);
        await AskAsync(service, version: 0);

        await ChangeAsync(service, version: 1);

        (await AskAsync(service, version: 1)).Should().ContainSingle().Which.Should()
            .Match<LanguageServerDiagnosticSet>(static set => !set.Partial && set.Diagnostics.Count == 1);
    }

    [Theory]
    [InlineData("csharp", LanguageServerTraits.NeedsUnixSockets)]
    [InlineData("biome", LanguageServerTraits.NeedsUnixSockets)]
    [InlineData("pyright", LanguageServerTraits.StartsProgramsFromNode)]
    [InlineData("basedpyright", LanguageServerTraits.StartsProgramsFromNode)]
    [InlineData("eslint", LanguageServerTraits.StartsProgramsFromNode)]
    [InlineData("typescript", LanguageServerTraits.StartsProgramsFromNode)]
    [InlineData("bash-language-server", LanguageServerTraits.StartsProgramsFromNode)]
    [InlineData("vim-language-server", LanguageServerTraits.StartsProgramsFromNode)]
    public async Task AServer_DeclaresWhatItNeeds_ThatASandboxMayNotAllow(string server, LanguageServerTraits needs)
    {
        var definition = new GeneratedLanguageServerRegistryProvider().GetAll().Single(definition => definition.Id == server);

        var launch = await definition.Provider.ResolveLaunchAsync(new LanguageServerLaunchContext
        {
            Root = Root, WorkspaceRoot = Root, Workspace = TestRuntimeWorkspace.Create(Root, resolveLinks: false),
            Definition = definition, Options = new LanguageServerOptions(), ToolResolver = new EveryTool(),
        });

        launch!.Traits.Should().Be(needs);
    }

    [Fact]
    public async Task AServer_ThatNeedsSockets_IsNotStarted_WhereTheyAreForbidden()
    {
        // It would find nothing in a file with errors.
        var servers = new FakeLanguageServer(static (_, _, _) => { }) { Prints = "/forbidden\n" };
        await using var service = await ServiceAsync(servers, traits: LanguageServerTraits.NeedsUnixSockets);

        (await OpenAsync(service)).Opened.Should().BeFalse();

        servers.Started.Should().BeEmpty();
        (await service.GetStatusAsync()).Should().ContainSingle().Which.Message.Should().Contain("needs Unix sockets");
    }

    private sealed class EveryTool : ILanguageServerToolResolver
    {
        public ValueTask<string?> FindExecutableAsync(string name, string root, CancellationToken cancellationToken = default) => new(name);
        public ValueTask<string?> FindNodeModuleAsync(string modulePath, string root, CancellationToken cancellationToken = default) => new(modulePath);
        public ValueTask<string?> FindLocalBinAsync(string name, string root, CancellationToken cancellationToken = default) => new(name);
    }

    [Fact]
    public async Task APackageWithAScope_IsNamedInFull()
    {
        var notes = new MissingToolNotes(new NoTools());

        await notes.FindNodeModuleAsync("@vue/typescript-plugin/package.json", Root);
        await notes.FindNodeModuleAsync("typescript/lib/tsserver.js", Root);

        notes.Explain().Should().Contain("'@vue/typescript-plugin'").And.Contain("'typescript'");
    }

    [Fact]
    public async Task AProgramThatTheSandboxCannotSee_IsNamedWithItsPlace_AndWhatToDo()
    {
        var folder = Directory.CreateTempSubdirectory("hpd-hidden-");
        try
        {
            string program = Path.Combine(folder.FullName, "ruff.exe");
            await System.IO.File.WriteAllTextAsync(program, "");
            var notes = new MissingToolNotes(new NoTools(), name => EnvironmentPrograms.OnPath([name + ".exe"], ["relative", folder.FullName]));

            await notes.FindExecutableAsync("ruff", Root);
            await notes.FindExecutableAsync("gopls", Root);

            notes.Explain().Should().Contain($"'{program}' is there").And.Contain("the environment's Programs").And.Contain("'gopls' is neither in the project");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private sealed class NoTools : ILanguageServerToolResolver
    {
        public ValueTask<string?> FindExecutableAsync(string name, string root, CancellationToken cancellationToken = default) => new((string?)null);
        public ValueTask<string?> FindNodeModuleAsync(string modulePath, string root, CancellationToken cancellationToken = default) => new((string?)null);
        public ValueTask<string?> FindLocalBinAsync(string name, string root, CancellationToken cancellationToken = default) => new((string?)null);
    }

    [Fact]
    public async Task AServer_ThatPublishesInSteps_IsNotTakenAtItsFirstEmptyWord()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                _ = Task.Run(async () =>
                {
                    Publish(server, version: 0, "");
                    await Task.Delay(400); // the syntax first, then the types
                    Publish(server, version: 0, Error);
                });
        }, Pushes);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        (await AskAsync(service, version: 0)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();
    }

    [Fact]
    public async Task AServer_ThatPublishesRightAfterItsWork_IsHeard()
    {
        var servers = FakeLanguageServer.ThatStarts(static (server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                _ = Task.Run(async () =>
                {
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"load","value":{"kind":"begin","title":"Reading the project"}}}""");
                    Publish(server, version: 0, "");
                    await Task.Delay(1500);
                    server.Send("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":"load","value":{"kind":"end"}}}""");
                    await Task.Delay(200);
                    Publish(server, version: 0, Error);
                });
        }, Pushes);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        (await AskAsync(service, version: 0)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();
    }

    [Fact]
    public async Task AServer_ThatLosesAChangeWhileItLoads_GetsItAfterItsFirstWord()
    {
        var loaded = false;
        var servers = FakeLanguageServer.ThatStarts((server, method, message) =>
        {
            if (method == "textDocument/didOpen")
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300);
                    loaded = true;
                    Publish(server, version: 0, "");
                });
            if (method == "textDocument/didChange" && loaded)
                Publish(server, version: 1, Error);
        }, Pushes);
        await using var service = await ServiceAsync(servers);
        await OpenAsync(service);

        await ChangeAsync(service, version: 1);

        (await AskAsync(service, version: 1)).SelectMany(static set => set.Diagnostics).Should().ContainSingle();
    }

    [Theory]
    [InlineData(LanguageServerTraits.None, true)]
    [InlineData(LanguageServerTraits.WantsOnlyTheText, false)]
    public async Task AServer_ThatWantsOnlyTheText_IsNotToldThatItsFileWasSavedOrChanged(LanguageServerTraits traits, bool told)
    {
        var servers = FakeLanguageServer.ThatStarts(static (_, _, _) => { }, Pulls);
        await using var service = await ServiceAsync(servers, traits: traits);
        await OpenAsync(service);

        await ChangeAsync(service, version: 1);
        await service.SaveDocumentAsync(new LanguageServerDocumentSaveRequest { Path = File, Uri = FileUri, Text = "text 1" });

        await service.NotifyWatchedFileChangedAsync(new LanguageServerWatchedFileChangeRequest { Path = File, Uri = FileUri, Kind = LanguageServerWatchedFileChangeKind.Changed });
        await service.NotifyWatchedFileChangedAsync(new LanguageServerWatchedFileChangeRequest { Path = Root + "/b.fake", Uri = FileUri.Replace("a.fake", "b.fake"), Kind = LanguageServerWatchedFileChangeKind.Created });

        var messages = servers.Started.Single().Messages;
        messages.Any(static message => message.Method == "textDocument/didSave").Should().Be(told);
        messages.Count(static message => message.Method == "workspace/didChangeWatchedFiles").Should().Be(told ? 2 : 1, "the other file is not open");
    }

    [Fact]
    public async Task TwoServersOfAFile_AreEachToldTheirOwnLanguage()
    {
        var servers = FakeLanguageServer.ThatStarts(static (_, _, _) => { }, Pushes);
        await using var service = await ServiceAsync(servers, others: new LanguageServerDefinition
        {
            Id = "other", Extensions = [".fake"], LanguageIds = new Dictionary<string, string> { [".fake"] = "other" }, Provider = new FakeProvider(),
        });

        await OpenAsync(service);

        servers.Started.Select(static server => server.Messages.Single(static message => message.Method == "textDocument/didOpen")
            .Message["params"]!["textDocument"]!["languageId"]!.GetValue<string>()).Should().BeEquivalentTo("fake", "other");
    }

    [Fact]
    public async Task AServer_IsToldItsDeclaredSettings_UnlessTheDeveloperHasOwn()
    {
        var provider = new StaticCommandLanguageServerProvider([".git"], "test-lsp", settings: """{"css":{"validate":true},"html":{}}""");
        var workspace = TestRuntimeWorkspace.Create(Root, resolveLinks: false);
        LanguageServerInitializationContext Context(params (string, object?)[] own) => new()
        {
            Root = Root, WorkspaceRoot = Root, Workspace = workspace, ToolResolver = null!,
            Definition = new LanguageServerDefinition { Id = "fake", Extensions = [".fake"], Provider = provider },
            Options = new LanguageServerOptions { WorkspaceConfiguration = own.ToDictionary(static pair => pair.Item1, static pair => pair.Item2) },
        };

        (await provider.CreateInitializationAsync(Context())).WorkspaceConfiguration.Keys.Should().BeEquivalentTo("css", "html");
        (await provider.CreateInitializationAsync(Context(("css", null)))).WorkspaceConfiguration.Keys.Should().BeEquivalentTo("html");
    }

    private static void Publish(FakeLanguageServer.Running server, int version, string diagnostics) => server.Send(
        $$$"""{"jsonrpc":"2.0","method":"textDocument/publishDiagnostics","params":{"uri":"{{{FileUri}}}","version":{{{version}}},"diagnostics":[{{{diagnostics}}}]}}""");

    private static ValueTask<LanguageServerOpenResult> OpenAsync(LanguageServerService service) => service.OpenDocumentAsync(
        new LanguageServerDocumentOpenRequest { Path = File, Uri = FileUri, LanguageId = "fake", Text = "text 0", Version = 0 });

    private static async Task ChangeAsync(LanguageServerService service, int version) => await service.ChangeDocumentAsync(
        new LanguageServerDocumentChangeRequest { Path = File, Uri = FileUri, LanguageId = "fake", Text = $"text {version}", Version = version });

    private static ValueTask<IReadOnlyList<LanguageServerDiagnosticSet>> AskAsync(LanguageServerService service, int version) =>
        service.GetDiagnosticsAsync(Question(version));

    private static LanguageServerDiagnosticRequest Question(int version) => new()
    {
        Path = File, Uri = FileUri, Mode = LanguageServerDiagnosticMode.Document, DocumentVersion = version,
        StartedAt = DateTimeOffset.UtcNow, Timeout = TimeSpan.FromSeconds(2),
    };

    private static LanguageServerProtocolClient Client(EnvironmentExecution binding, LanguageServerTraits traits = default) => new(
        "test-lsp",
        "/workspace",
        new LanguageServerLaunchDescriptor { FileName = "/guest/bin/test-lsp", Arguments = ["--stdio"], Traits = traits },
        new LanguageServerOptions(),
        processExecution: binding);

    private static async Task<LanguageServerService> ServiceAsync(
        FakeLanguageServer servers, TimeSpan? lookAgainAfter = null, LanguageServerTraits traits = default, params LanguageServerDefinition[] others)
    {
        var service = new LanguageServerService(new LanguageServerOptions
        {
            WorkspaceFolders = [Root],
            Servers = [new LanguageServerDefinition
            {
                Id = "fake",
                Extensions = [".fake"],
                LanguageIds = new Dictionary<string, string> { [".fake"] = "fake" },
                Provider = new FakeProvider(traits),
            }, .. others],
        }) { LookAgainAfter = lookAgainAfter ?? TimeSpan.FromMinutes(1) };
        await service.ConfigureRuntimeAsync(Binding(servers), TestRuntimeWorkspace.Create(Root, resolveLinks: false));
        return service;
    }

    private static EnvironmentExecution Binding(IProcessProvider processes) => new()
    {
        EnvironmentId = "test-environment",
        Commands = new EnvironmentCommandAccess
        {
            Processes = processes,
            Target = new TargetHandle<ExecutionUnit>(
                new TargetRoute { Kind = new TargetKind("execution-unit"), Scope = new ResourceScope("test"), ProviderId = processes.ProviderId },
                TargetHandleLifetime.Lease,
                TargetHandleAuthority.Observe | TargetHandleAuthority.Control | TargetHandleAuthority.Invoke),
            Isolation = ProcessIsolationPolicy.Default,
            EnforcementLocation = SandboxEnforcementLocation.Host,
        },
    };

    private sealed class FakeProvider(LanguageServerTraits traits = default) : ILanguageServerProvider
    {
        public string ConfigurationIdentity => "fake:v1";

        public ValueTask<string?> ResolveRootAsync(LanguageServerRootContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<string?>(context.WorkspaceRoot);

        public ValueTask<LanguageServerLaunchDescriptor?> ResolveLaunchAsync(LanguageServerLaunchContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<LanguageServerLaunchDescriptor?>(new LanguageServerLaunchDescriptor { FileName = "/fake", Traits = traits });

        public ValueTask<LanguageServerInitialization> CreateInitializationAsync(LanguageServerInitializationContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new LanguageServerInitialization());
    }
}
