using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.ToolHarness.Coding.Tests;
using HPD.Agent.Validation;
using HPDOS.ToolHarnesses.Middleware;
using HPD.Agent.Tests.Shared;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>Agents that work in their runtime's environment (<see cref="AgentRuntimeBuilder.WithEnvironment"/>).</summary>
public sealed class CodingEnvironmentTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hpd-environment-");
    private readonly string _project;
    private readonly string _docs;

    public CodingEnvironmentTests()
    {
        _project = _root.CreateSubdirectory("project").FullName;
        _docs = _root.CreateSubdirectory("docs").FullName;
    }

    public void Dispose() => _root.Delete(recursive: true);

    [RequiresBubblewrapFact]
    public async Task AnAgentThatSaysNothing_GetsFilesAndCommands()
    {
        var model = new Script(Call("WriteFile", new { path = "a.txt", content = "from a tool" }), Command("cat a.txt > b.txt"));
        var environment = new CountingEnvironment(new LocalEnvironment(_project));
        await using var runtime = await BuildAsync(environment, model, Coder());

        await RunAsync(runtime);

        Assert.Equal("from a tool", File.ReadAllText(Path.Combine(_project, "a.txt")).Trim());
        Assert.Equal("from a tool", File.ReadAllText(Path.Combine(_project, "b.txt")).Trim());
        Assert.Equal(runtime.Environment!.Id, environment.Sessions.Single().Id);
    }

    [RequiresBubblewrapFact]
    public async Task AReadOnlyAgent_CanWriteWithNeitherAToolNorACommand()
    {
        File.WriteAllText(Path.Combine(_project, "a.txt"), "original");
        var model = new Script(Call("WriteFile", new { path = "new.txt", content = "x" }), Command("echo x > a.txt; echo x > c.txt"));
        await using var runtime = await BuildAsync(
            new LocalEnvironment(_project), model, Coder().UseEnvironment(e => e.Files(readOnly: true)));

        await RunAsync(runtime);

        Assert.Equal(2, model.Results.Count);
        Assert.Contains("ran", model.Results[1], StringComparison.Ordinal);
        Assert.Equal(["a.txt"], Directory.GetFiles(_project).Select(Path.GetFileName));
        Assert.Equal("original", File.ReadAllText(Path.Combine(_project, "a.txt")));
    }

    [RequiresBubblewrapFact]
    public async Task ARunCanTakeWritingAway_AndTheNextRunHasItAgain()
    {
        var model = new Script(Call("WriteFile", new { path = "first.txt", content = "x" }));
        await using var runtime = await BuildAsync(new LocalEnvironment(_project), model, Coder());

        await RunAsync(runtime, new AgentRunConfig { Environment = new() { Files = AgentFileAccess.ReadOnly } });
        Assert.False(File.Exists(Path.Combine(_project, "first.txt")));

        model.Restart(Call("WriteFile", new { path = "second.txt", content = "x" }));
        await RunAsync(runtime);
        Assert.True(File.Exists(Path.Combine(_project, "second.txt")));
    }

    [RequiresBubblewrapFact]
    public async Task ARunCannotGiveMoreThanTheDefinition()
    {
        var model = new Script(Call("WriteFile", new { path = "a.txt", content = "x" }));
        await using var runtime = await BuildAsync(
            new LocalEnvironment(_project), model, Coder().UseEnvironment(e => e.Files(readOnly: true)));

        await RunAsync(runtime, new AgentRunConfig { Environment = new() { Files = AgentFileAccess.ReadWrite } });

        Assert.Single(model.Results);
        Assert.Empty(Directory.GetFiles(_project));
    }

    [RequiresBubblewrapFact]
    public async Task ASubAgentHasItsOwnAccess_ButNotWhatTheRunTookAway()
    {
        // The child is a coder with its own definition; the parent's run is limited to reading.
        foreach (var limited in new[] { false, true })
        {
            var model = new Script(
                new ScriptedCall("SubAgents", new
                {
                    invocation = new { mode = "synchronous" },
                    arguments = new { request = new { action = "worker", input = "Write child.txt.", context = "fresh" } }
                }))
            { Child = [Call("WriteFile", new { path = $"child-{limited}.txt", content = "x" })] };
            await using var runtime = await BuildAsync(new LocalEnvironment(_project), model, Coder());

            await RunAsync(runtime, limited ? new AgentRunConfig { Environment = new() { Files = AgentFileAccess.ReadOnly } } : null);

            Assert.Single(model.ChildResults);
            Assert.Equal(!limited, File.Exists(Path.Combine(_project, $"child-{limited}.txt")));
        }
    }

    [RequiresBubblewrapFact]
    public async Task AgentsOfOneRuntime_UseDifferentFolders()
    {
        var model = new Script(Command($"echo x > '{_docs}/docs.txt'; echo x > '{_project}/project.txt'"));
        var environment = new LocalEnvironment { Folders = { ["project"] = _project, ["docs"] = _docs } };
        await using var runtime = await BuildAsync(environment, model,
            Coder().UseEnvironment(e => e.Files("docs").Files("project", readOnly: true).Commands()));

        await RunAsync(runtime);

        Assert.Contains("ran", Assert.Single(model.Results), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_docs, "docs.txt")));
        Assert.False(File.Exists(Path.Combine(_project, "project.txt")));
    }

    [RequiresBubblewrapFact]
    public async Task AgentsOfOneRuntime_WorkInDifferentEnvironments()
    {
        // Each agent sees one of them, under the same path, and one that no agent works in never opens.
        var model = new Script(Command("pwd; echo x > here.txt"));
        var unused = new CountingEnvironment(new LocalEnvironment(_docs));
        await using var runtime = await BuildAsync(new LocalEnvironment(_project), model, Coder(), configure: builder => builder
            .AddEnvironment("docs", new LocalEnvironment(_docs))
            .AddEnvironment("unused", unused)
            .AddAgent("writer", Scripted(Coder().UseEnvironment("docs"))));

        await RunAsync(runtime, agent: "writer");
        Assert.Contains("ran", Assert.Single(model.Results), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_project));
        Assert.Equal("here.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(_docs))));
        Assert.Null(runtime.Environment!.Id);

        model.Restart(Command("echo x > there.txt"));
        await RunAsync(runtime);
        Assert.Equal("there.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(_project))));
        Assert.Equal(["default", "docs", "unused"], runtime.Environments.Select(environment => environment.Name).Order());
        Assert.NotEqual(runtime.Environment.Id, runtime.Environments["docs"].Id);
        Assert.Empty(unused.Sessions);
    }

    [RequiresBubblewrapFact]
    public async Task AnEnvironmentThatStopped_IsReplaced_AndTheOthersStay()
    {
        await using var runtime = await BuildAsync(new LocalEnvironment(_project), new Script(), Coder(), configure: builder => builder
            .AddEnvironment("docs", new LocalEnvironment(_docs))
            .AddAgent("writer", Scripted(Coder().UseEnvironment("docs"))));
        var events = new System.Collections.Concurrent.ConcurrentQueue<EnvironmentPartReplacedEvent>();
        using var subscription = runtime.Subscribe<EnvironmentPartReplacedEvent>(events.Enqueue);
        var sessions = new Dictionary<string, string>();
        foreach (var agent in new[] { "coder", "writer", "coder", "writer" })
        {
            if (!sessions.TryGetValue(agent, out var session))
                sessions.Add(agent, session = (await runtime.CreateSessionAsync()).SessionId);
            else if (agent == "coder")
                await runtime.Environments["docs"].StopAsync();
            await runtime.RunAsync("Go.", session, agentId: agent);
        }

        await ArrivedAsync(events);
        Assert.Equal((runtime.Environments["docs"].Id, "docs"), (Assert.Single(events).EnvironmentId, events.First().EnvironmentName));
    }

    [Fact]
    public async Task AnAgentThatNamesAnEnvironmentTheRuntimeDoesNotHave_IsRefusedWithTheOnesItHas()
    {
        var error = await Assert.ThrowsAsync<ValidationException>(() => BuildAsync(
            new LocalEnvironment(_project), new Script(), Coder().UseEnvironment("gpu"),
            configure: builder => builder.AddEnvironment("docs", new LocalEnvironment(_docs))));

        Assert.Contains($"{EnvironmentErrorCodes.PartMissing}: 'environment.name': The runtime has no environment named 'gpu'. It has default, docs.",
            error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARuntimeNeedsNoDefaultEnvironment_WhenItsAgentsNameTheirs()
    {
        await using (var runtime = await BuildAsync(null, new Script(), Coder().UseEnvironment("docs"),
            configure: builder => builder.AddEnvironment("docs", new LocalEnvironment(_docs))))
            Assert.Null(runtime.Environment);

        var error = await Assert.ThrowsAsync<ValidationException>(() => BuildAsync(null, new Script(), Coder(),
            configure: builder => builder.AddEnvironment("docs", new LocalEnvironment(_docs))));
        Assert.Contains("no default environment. Name one of its others in 'environment.name': docs.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEnvironmentsName_IsUniqueAndNotTheDefaultOne()
    {
        var builder = new AgentRuntimeBuilder().AddEnvironment("docs", new LocalEnvironment(_docs));

        Assert.Throws<ArgumentException>(() => builder.AddEnvironment("docs", new LocalEnvironment(_docs)));
        Assert.Throws<ArgumentException>(() => builder.AddEnvironment("default", new LocalEnvironment(_docs)));
        Assert.Throws<ArgumentException>(() => builder.AddEnvironment("Not A Name", new LocalEnvironment(_docs)));
    }

    [Fact]
    public async Task AnAgentWithoutSuchTools_NeverOpensTheEnvironment()
    {
        var environment = new CountingEnvironment(new LocalEnvironment(_project));
        await using var runtime = await BuildAsync(environment, new Script(), new AgentConfig { Name = "chat" });

        await RunAsync(runtime);

        Assert.Empty(environment.Sessions);
        Assert.Null(runtime.Environment!.Id);
        Assert.Equal(EnvironmentHealthState.Closed, runtime.Environment.Health.State);
    }

    [Fact]
    public async Task TheRuntimeClosesWhatItOpened_AndCanStopItEarly()
    {
        var environment = new CountingEnvironment(new LocalEnvironment(_project));
        var runtime = await BuildAsync(environment, new Script(), Coder());
        await runtime.Environment!.OpenAsync();
        await runtime.Environment.OpenAsync();
        var first = Assert.Single(environment.Sessions);

        await runtime.Environment.StopAsync();
        Assert.Equal(EnvironmentHealthState.Closed, first.Health.State);
        await runtime.Environment.OpenAsync();
        Assert.Equal(2, environment.Sessions.Count);

        await runtime.DisposeAsync();
        Assert.All(environment.Sessions, session => Assert.Equal(EnvironmentHealthState.Closed, session.Health.State));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await runtime.Environment.OpenAsync());
        Assert.All(environment.RuntimeIds, id => Assert.Equal("runtime-1", id));
    }

    [RequiresBubblewrapFact]
    public async Task AThreadWhoseSandboxWasReplaced_IsToldOnce_BeforeItsAgentAnswers()
    {
        var model = new Script();
        await using var runtime = await BuildAsync(new LocalEnvironment(_project), model, Coder());
        var events = new System.Collections.Concurrent.ConcurrentQueue<EnvironmentPartReplacedEvent>();
        using var subscription = runtime.Subscribe<EnvironmentPartReplacedEvent>(events.Enqueue);
        var worked = (await runtime.CreateSessionAsync()).SessionId;

        await RunInAsync(runtime, worked);
        await RunInAsync(runtime, worked);
        Assert.Empty(events);
        await runtime.Environment!.StopAsync();
        model.Requests.Clear();
        await RunInAsync(runtime, worked);

        var replaced = Assert.Single(events);
        Assert.Equal((runtime.Environment.Id, "sandbox", "default"), (replaced.EnvironmentId, replaced.PartKind, replaced.PartName));
        Assert.Contains("<agent_notification source=\"environment\" sandbox=\"default\">", model.Requests[0], StringComparison.Ordinal);

        // A thread that starts now has lost nothing, and the first one is not told again.
        model.Requests.Clear();
        await RunAsync(runtime);
        Assert.DoesNotContain("agent_notification", Assert.Single(model.Requests), StringComparison.Ordinal);
        await RunInAsync(runtime, worked);
        Assert.Single(events);
    }

    [RequiresBubblewrapTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASandboxThatEndsDuringARun_EndsTheRun_AndTheNextRunWorks(bool replaced)
    {
        var environment = new LosableEnvironment(new LocalEnvironment(_project));
        var model = new Script(Command("echo one >> a.txt"), Command("echo two >> a.txt"), Command("echo three >> a.txt"));
        await using var runtime = await BuildAsync(environment, model, Coder());
        var session = (await runtime.CreateSessionAsync()).SessionId;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<MessageTurnErrorEvent>();
        var notices = new System.Collections.Concurrent.ConcurrentQueue<EnvironmentPartReplacedEvent>();
        using var onError = runtime.Subscribe<MessageTurnErrorEvent>(errors.Enqueue);
        using var onNotice = runtime.Subscribe<EnvironmentPartReplacedEvent>(notices.Enqueue);
        // The harness is opened, then the first command runs, then the sandbox ends under the second.
        model.OnRequest = async count =>
        {
            if (count == 3) await (replaced ? environment.ReplaceAsync() : runtime.Environment!.StopAsync().AsTask());
        };

        await Assert.ThrowsAnyAsync<Exception>(() => RunInAsync());

        await ArrivedAsync(errors);
        var error = Assert.Single(errors);
        Assert.StartsWith(EnvironmentErrorCodes.Lost, error.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(EnvironmentErrorCodes.Lost, error.ErrorCode);
        Assert.Equal(3, model.Requests.Count);
        Assert.DoesNotContain("three", File.ReadAllText(Path.Combine(_project, "a.txt")), StringComparison.Ordinal);
        Assert.Empty(notices);

        model.OnRequest = null;
        model.Restart();
        await RunInAsync();
        await ArrivedAsync(notices);
        Assert.Single(notices);
        Assert.Contains("source=\"environment\"", model.Requests[3], StringComparison.Ordinal);

        async Task RunInAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await runtime.RunAsync("Go.", session, cancellationToken: timeout.Token);
        }
    }

    public static TheoryData<string, string> Mistakes => new()
    {
        { "sandbox", EnvironmentErrorCodes.PartMissing },
        { "folder", EnvironmentErrorCodes.PartMissing },
        { "write", EnvironmentErrorCodes.FeatureMissing },
        { "desktop", EnvironmentErrorCodes.FeatureMissing },
        { "commands", EnvironmentErrorCodes.SettingsInvalid },
        { "harness", EnvironmentErrorCodes.SettingsInvalid },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public async Task ADefinitionTheEnvironmentCannotSatisfy_IsRefusedWhenBuiltAndWhenSaved(string mistake, string code)
    {
        IAgentEnvironment environment = new LocalEnvironment { Folders = { ["docs"] = new FolderDefinition(_docs) { ReadOnly = true } } };
        var agent = Coder();
        agent.UseEnvironment(e => _ = mistake switch
        {
            "sandbox" => e.Sandbox("gpu"),
            "folder" => e.Files("project"),
            "write" => e.Files("docs"),
            "desktop" => e.Desktop(),
            "commands" => e.NoFiles().Commands(),
            _ => e.NoFiles(),
        });

        var built = await Assert.ThrowsAsync<ValidationException>(() => BuildAsync(environment, new Script(), agent));
        Assert.Contains(code, built.Message, StringComparison.Ordinal);
        Assert.Contains("coder", built.Message, StringComparison.Ordinal);

        var definition = Coder();
        definition.Environment = agent.Environment;
        await using var runtime = await BuildAsync(environment, new Script(), Coder());
        var saved = await Assert.ThrowsAsync<ValidationException>(() => runtime.Agents.CreateAsync("saved", definition));
        Assert.Contains(code, saved.Message, StringComparison.Ordinal);
        Assert.Contains("'saved'", saved.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentSavedByAnotherRuntime_IsCheckedWhenItRuns()
    {
        var store = new InMemoryAgentStore();
        var definition = Coder().UseEnvironment(e => e.Files("docs").Commands());
        await using (var first = await BuildAsync(new LocalEnvironment { Folders = { ["docs"] = _docs } }, new Script(), Coder(), store))
            await first.Agents.CreateAsync("writer", definition);

        await using var second = await BuildAsync(new LocalEnvironment { Folders = { ["project"] = _project } }, new Script(), Coder(), store);
        var loaded = (await second.Agents.GetAsync("writer"))!.Config;
        Assert.Equal(definition.Environment, loaded.Environment);
        var failed = await Assert.ThrowsAsync<AgentBuildFailedException>(async () => await second.InspectCapabilitiesAsync("writer"));
        var error = Assert.IsType<ValidationException>(failed.InnerException);
        Assert.Contains(EnvironmentErrorCodes.PartMissing, error.Message, StringComparison.Ordinal);
        Assert.Contains("'writer'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskingForSomething_WithoutAnEnvironment_IsRefused()
    {
        var error = await Assert.ThrowsAsync<ValidationException>(() =>
            BuildAsync(null, new Script(), Coder().UseEnvironment(e => e.Files())));
        Assert.Contains("WithEnvironment", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHarnessThatNeedsFiles_WithoutAnEnvironment_IsRefused()
    {
        var error = await Assert.ThrowsAsync<ValidationException>(() => BuildAsync(null, new Script(), Coder()));
        Assert.Contains("needs 'files', but the runtime has no environment", error.Message, StringComparison.Ordinal);
    }

    [RequiresBubblewrapFact]
    public async Task AnAgentWorksWhereItsDefinitionSays_AlsoAfterARestart()
    {
        var store = new FileSessionStore(_root.CreateSubdirectory("sessions").FullName, CodingEventTestCodec.Codec);
        string session;
        await using (var runtime = await TwoPlacesAsync(new Script(Command("echo x > one.txt")), OnDocs(), store))
        {
            session = (await runtime.CreateSessionAsync()).SessionId;
            await RunInAsync(runtime, session);
            Assert.Null(runtime.Environment!.Id);
        }

        await using (var runtime = await TwoPlacesAsync(new Script(Command("echo x > one.txt"), Command("echo x > two.txt")), OnDocs(), store))
            await RunInAsync(runtime, session);

        Assert.Equal(["one.txt", "two.txt"], Files(_docs));
        Assert.Empty(Files(_project));
    }

    [RequiresBubblewrapFact]
    public async Task ASubAgentThatNamesNoPlace_WorksWhereItsCallerDoes()
    {
        var model = new Script(
            new ScriptedCall("SubAgents", new
            {
                invocation = new { mode = "synchronous" },
                arguments = new { request = new { action = "worker", input = "Write child.txt.", context = "fresh" } }
            }))
        { Child = [Call("WriteFile", new { path = "child.txt", content = "x" })] };
        await using var runtime = await TwoPlacesAsync(model, OnDocs());

        await RunAsync(runtime);

        Assert.Single(model.ChildResults);
        Assert.Equal(["child.txt"], Files(_docs));
        Assert.Empty(Files(_project));
    }

    [RequiresBubblewrapFact]
    public async Task ARunConfigChoosesThePlace_ForThatRunOnly_AndAddsNoRights()
    {
        var model = new Script(Command("echo x > one.txt"));
        await using var runtime = await TwoPlacesAsync(model, Coder().UseEnvironment("default"));
        var session = (await runtime.CreateSessionAsync()).SessionId;
        System.Collections.Concurrent.ConcurrentQueue<RunPlace?> places = [];
        using var started = runtime.Subscribe<MessageTurnStartedEvent>(turn => places.Enqueue(turn.Place));

        await RunInAsync(runtime, session, new() { Environment = new() { Name = "docs" } });
        Assert.Equal(["one.txt"], Files(_docs));

        model.Restart(Command("echo x > two.txt"));
        await RunInAsync(runtime, session);
        Assert.Equal(["two.txt"], Files(_project));

        model.Restart(Call("WriteFile", new { path = "three.txt", content = "x" }));
        await RunInAsync(runtime, session, new() { Environment = new() { Name = "docs", Files = AgentFileAccess.ReadOnly } });
        Assert.Single(model.Results);
        Assert.Equal(["one.txt"], Files(_docs));
        await ArrivedAsync(places, 3);
        Assert.Equal([new RunPlace("docs"), null, new RunPlace("docs")], places);
    }

    [Fact]
    public async Task ARunConfigThatNamesAPlaceThatIsNotThere_FailsTheRun()
    {
        await using var runtime = await TwoPlacesAsync(new Script(), Coder(), first: new LocalEnvironment(_project));

        var error = await Assert.ThrowsAsync<AgentEnvironmentException>(() => RunAsync(runtime, new() { Environment = new() { Name = "gone" } }));
        Assert.Equal(EnvironmentErrorCodes.PartMissing, error.Code);
        Assert.Contains("docs", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The worker names no place. The agent's own definition says "default".</summary>
    [RequiresBubblewrapTheory]
    [InlineData(null, "docs")]
    [InlineData("default", "default")]
    public async Task ASubAgentWritesWhereItsConfigSays_OrElseWithItsCaller(string? subAgents, string expected)
    {
        var model = new Script(
            new ScriptedCall("SubAgents", new
            {
                invocation = new { mode = "synchronous" },
                arguments = new { request = new { action = "worker", input = "Write child.txt.", context = "fresh" } }
            }))
        { Child = [Call("WriteFile", new { path = "child.txt", content = "x" })] };
        await using var runtime = await TwoPlacesAsync(model, Coder().UseEnvironment("default"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token,
            runConfig: new() { Environment = new() { Name = "docs" } },
            subAgentRunConfigs: subAgents is null ? null : [new() { Target = SubAgentTarget.All, Environment = new() { Name = subAgents } }]);

        Assert.Single(model.ChildResults);
        Assert.Equal(expected == "docs" ? ["child.txt"] : [], Files(_docs));
        Assert.Equal(expected == "docs" ? [] : ["child.txt"], Files(_project));
    }

    [RequiresBubblewrapFact]
    public async Task ASandboxCreatedWhileTheRuntimeRuns_IsWorkedIn_AndDeleted()
    {
        var model = new Script(Command("echo x > one.txt"));
        await using var runtime = await BuildAsync(new LocalEnvironment(_project), model, Coder());
        var sandboxes = runtime.Environment!.Sandboxes;
        var inReview = new AgentRunConfig { Environment = new() { Sandbox = "review" } };
        Assert.Equal(EnvironmentErrorCodes.PartMissing, (await Assert.ThrowsAsync<AgentEnvironmentException>(() => RunAsync(runtime, inReview))).Code);

        await sandboxes.CreateAsync("review", new() { ReadOnly = true });

        Assert.Equal([("default", true, false), ("review", false, false)], sandboxes.List().Select(part => (part.Name, part.Declared, part.InUse)));
        await RunAsync(runtime, inReview);
        Assert.Single(model.Results);
        Assert.Empty(Files(_project));

        // It is there again after the environment was stopped, as long as the runtime lives.
        await runtime.Environment.StopAsync();
        Assert.Equal(2, sandboxes.List().Count);
        model.Restart(Command("echo x > two.txt"));
        await RunAsync(runtime, inReview);
        Assert.Single(model.Results);
        Assert.Empty(Files(_project));

        await sandboxes.DeleteAsync("review");
        Assert.Single(sandboxes.List());
        Assert.Equal(EnvironmentErrorCodes.PartMissing, (await Assert.ThrowsAsync<AgentEnvironmentException>(() => RunAsync(runtime, inReview))).Code);
        Assert.Equal(EnvironmentErrorCodes.PartDeclared,
            (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await sandboxes.DeleteAsync("default"))).Code);
    }

    [RequiresBubblewrapFact]
    public async Task AnEnvironmentAddedWhileTheRuntimeRuns_IsWorkedIn_AndRemoved()
    {
        var model = new Script(Command("echo x > one.txt"));
        await using var runtime = await BuildAsync(new LocalEnvironment(_project), model, Coder());
        var onDocs = new AgentRunConfig { Environment = new() { Name = "docs" } };

        var docs = runtime.Environments.Add("docs", new LocalEnvironment(_docs));
        Assert.Contains("docs", runtime.Composition.Environments.Keys);
        await RunAsync(runtime, onDocs);
        Assert.Equal(["one.txt"], Files(_docs));
        Assert.Equal(EnvironmentErrorCodes.PartExists,
            Assert.Throws<AgentEnvironmentException>(() => runtime.Environments.Add("docs", new LocalEnvironment(_docs))).Code);

        await runtime.Environments.RemoveAsync("docs");
        Assert.Equal(EnvironmentHealthState.Closed, docs.Health.State);
        Assert.Equal(EnvironmentErrorCodes.PartMissing, (await Assert.ThrowsAsync<AgentEnvironmentException>(() => RunAsync(runtime, onDocs))).Code);
        Assert.Equal(EnvironmentErrorCodes.PartDeclared,
            (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await runtime.Environments.RemoveAsync("default"))).Code);
    }

    /// <summary>A run, and work it left in the background, keep what they use until they end.</summary>
    [RequiresBubblewrapTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatIsInUse_IsDeletedOnlyByForce(bool inTheBackground)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = HPDAIFunctionFactory.Create(async (_, context, token) =>
        {
            if (!inTheBackground)
                await WaitAsync(token);
            else
                // Told that it has ended, the agent would go on, in the sandbox that is to be deleted.
                await context.StartOperationAsync("wait", null, new AgentOperationNotificationPolicy { IncludeTerminal = false }, async (_, stop) =>
                {
                    await WaitAsync(stop);
                    return new AgentOperationCompletion("waited");
                }, CancellationToken.None);
            return "waited";
        }, new HPDAIFunctionFactoryOptions { Name = "Wait" });
        await using var runtime = await BuildAsync(
            new LocalEnvironment(_project), new Script(Call("Wait", new { })), Coder().WithNativeFunction(wait),
            configure: builder => builder.AddEnvironment("other", new LocalEnvironment(_docs)));
        await runtime.Environment!.Sandboxes.CreateAsync("anna", new());
        var added = runtime.Environments.Add("box", new LocalEnvironment(_root.CreateSubdirectory("box").FullName));

        var run = RunAsync(runtime, new() { Environment = new() { Sandbox = "anna" } });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
        if (inTheBackground)
            await run;

        var refused = await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await runtime.Environment.Sandboxes.DeleteAsync("anna"));
        Assert.Equal(EnvironmentErrorCodes.PartInUse, refused.Code);
        Assert.Contains("agent 'coder'", refused.Message, StringComparison.Ordinal);
        Assert.True(runtime.Environment.Sandboxes.List().Single(part => part.Name == "anna").InUse);
        // Nobody works in the other one.
        await runtime.Environments.RemoveAsync(added.Name);

        release.SetResult();
        await run;
        for (var watch = System.Diagnostics.Stopwatch.StartNew();
             runtime.Environment.Sandboxes.List().Any(part => part.InUse) && watch.Elapsed < TimeSpan.FromSeconds(10);)
            await Task.Delay(10);
        await runtime.Environment.Sandboxes.DeleteAsync("anna");

        async Task WaitAsync(CancellationToken token)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        }
    }

    private sealed record Counter(string Name)
    {
        public int Value { get; set; }
    }

    private sealed record CounterDefinition : ServiceDefinition<Counter>
    {
        public override string? Feature => "counter";

        public override ValueTask<Counter> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new Counter(start.Name));
    }

    /// <summary>A tool reaches a service only when its agent was given it. The agent needs no harness for it.</summary>
    [Fact]
    public async Task ATool_UsesAServiceItsAgentWasGiven()
    {
        var count = HPDAIFunctionFactory.Create(async (_, context, token) =>
        {
            try { return $"count {++(await context.Environment.OpenServiceAsync<Counter>(cancellationToken: token)).Value}"; }
            catch (AgentEnvironmentException error) { return error.Code; }
        }, new HPDAIFunctionFactoryOptions { Name = "Count" });
        AgentConfig Agent() => new AgentConfig { Name = "coder" }.WithNativeFunction(count);
        var model = new Script(Call("Count", new { }), Call("Count", new { }));
        IAgentEnvironment Environment() => new LocalEnvironment(_project) { Services = { ["visits"] = new CounterDefinition() } };
        var replaced = new System.Collections.Concurrent.ConcurrentQueue<EnvironmentPartReplacedEvent>();
        await using var runtime = await BuildAsync(Environment(), model, Agent().UseEnvironment(e => e.Services("visits")));
        using var events = runtime.Subscribe<EnvironmentPartReplacedEvent>(replaced.Enqueue);

        var one = (await runtime.CreateSessionAsync()).SessionId;
        await RunInAsync(runtime, one);
        Assert.Equal(["count 1", "count 2"], model.Results);

        // A run can take it away.
        model.Restart(Call("Count", new { }));
        await RunInAsync(runtime, (await runtime.CreateSessionAsync()).SessionId, new() { Environment = new() { Services = [] } });
        Assert.Equal([EnvironmentErrorCodes.PartMissing], model.Results);

        // It is new after it was started again, and the thread that had used it is told.
        await runtime.Environment!.Services.RestartAsync("visits");
        model.Restart(Call("Count", new { }));
        await RunInAsync(runtime, one);
        Assert.Equal(["count 1"], model.Results);
        await ArrivedAsync(replaced);
        Assert.Equal((EnvironmentPartKinds.Service, "visits"), (Assert.Single(replaced).PartKind, replaced.Single().PartName));

        // One created now is used by an agent that names it, and an agent that names one that is not there is refused.
        await runtime.Environment.Services.CreateAsync("clicks", new CounterDefinition());
        Assert.Equal(["visits", "clicks"], runtime.Environment.Features["counter"]!.Parts.Select(part => part.Name));
        await runtime.Environment.Services.DeleteAsync("clicks");
        var missing = await Assert.ThrowsAnyAsync<Exception>(async () => await BuildAsync(Environment(), model, Agent().UseEnvironment(e => e.Services("clicks"))));
        Assert.Contains(EnvironmentErrorCodes.PartMissing, missing.Message, StringComparison.Ordinal);
    }

    [RequiresBubblewrapFact]
    public async Task ARunWhoseSandboxIsDeletedByForce_Fails()
    {
        AgentRuntime? running = null;
        var delete = HPDAIFunctionFactory.Create(async (_, _, token) =>
        {
            await running!.Environment!.Sandboxes.DeleteAsync("anna", force: true, token);
            return "deleted";
        }, new HPDAIFunctionFactoryOptions { Name = "Delete" });
        await using var runtime = running = await BuildAsync(
            new LocalEnvironment(_project), new Script(Call("Delete", new { }), Command("echo x > late.txt")), Coder().WithNativeFunction(delete));
        await runtime.Environment!.Sandboxes.CreateAsync("anna", new());

        var error = await Assert.ThrowsAsync<AgentEnvironmentException>(() => RunAsync(runtime, new() { Environment = new() { Sandbox = "anna" } }));

        Assert.Equal(EnvironmentErrorCodes.Lost, error.Code);
        Assert.Empty(Files(_project));
    }

    [Fact]
    public async Task APlaceThatIsGone_OrLacksWhatTheAgentNeeds_IsRefused_InsteadOfUsingTheDefault()
    {
        await using var runtime = await TwoPlacesAsync(new Script(), Coder(), first: new LocalEnvironment { Folders = { ["project"] = _project } });

        Refused(EnvironmentErrorCodes.PartMissing, new("gone"), Coder());
        Refused(EnvironmentErrorCodes.PartMissing, new("docs", "gone"), Coder());
        var needsProject = Coder().UseEnvironment(e => e.Files("project"));
        Assert.Contains("which environment 'docs' does not have", Refused(EnvironmentErrorCodes.PartMissing, new("docs"), needsProject), StringComparison.Ordinal);

        string Refused(string code, RunPlace place, AgentConfig agent)
        {
            var error = Assert.Throws<AgentEnvironmentException>(() => runtime.Environments.For(place, agent, runtime.Composition));
            Assert.Equal(code, error.Code);
            return error.Message;
        }
    }

    private static AgentConfig OnDocs() => Coder().UseEnvironment("docs");

    private Task<AgentRuntime> TwoPlacesAsync(Script model, AgentConfig agent, ISessionStore? store = null, IAgentEnvironment? first = null) =>
        BuildAsync(first ?? new LocalEnvironment(_project), model, agent, configure: builder =>
        {
            builder.AddEnvironment("docs", new LocalEnvironment(_docs));
            if (store is not null) builder.WithSessionStore(store);
        });

    private static async Task RunInAsync(AgentRuntime runtime, string session, AgentRunConfig? run = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await runtime.RunAsync("Go.", session, runConfig: run, cancellationToken: timeout.Token);
    }

    private static string[] Files(string folder) => [.. Directory.GetFiles(folder).Select(file => Path.GetFileName(file)).Order()];

    [RequiresBubblewrapFact]
    public async Task ACommandAllowedForGood_IsStillAllowedAfterARestart()
    {
        // A saved rule is only used where it was given: its scope must be the same each time the environment opens.
        var first = await ScopeAsync(new LocalEnvironment(_project), Coder());
        var second = await ScopeAsync(new LocalEnvironment(_project), Coder());

        Assert.NotEqual(first.OpenedId, second.OpenedId);
        Assert.Equal(first.Scope, second.Scope);
        Assert.Equal((EnvironmentPartNames.Default, EnvironmentPartNames.Default), (first.Scope.Environment, first.Scope.Sandbox));
    }

    [RequiresBubblewrapFact]
    public async Task ACommandAllowedForGood_IsNotAllowedInAnotherSandbox()
    {
        // The same folder, but what a sandbox may do is its own, so an answer given for one says nothing about the other.
        LocalEnvironment Environment() => new(_project)
        {
            Sandboxes = { ["closed"] = new() { Internet = SandboxInternet.Blocked }, ["open"] = new() { Internet = SandboxInternet.Only("example.com") } }
        };
        var closed = await ScopeAsync(Environment(), Coder().UseEnvironment(e => e.Sandbox("closed")));
        var open = await ScopeAsync(Environment(), Coder().UseEnvironment(e => e.Sandbox("open")));

        Assert.Equal(closed.Scope.RootPath, open.Scope.RootPath);
        Assert.NotEqual(closed.Scope, open.Scope);
    }

    /// <summary>What a command allowed for good is saved with, and the id of the opened environment it ran in.</summary>
    private async Task<(ExecuteCommandPermissionWorkspaceScope Scope, string OpenedId)> ScopeAsync(IAgentEnvironment environment, AgentConfig agent)
    {
        (ExecuteCommandPermissionWorkspaceScope, string)? found = null;
        var probe = HPDAIFunctionFactory.Create((_, context, _) =>
        {
            var process = context.RuntimeCapabilities.GetRequired<RuntimeProcessExecutionBinding>();
            var workspace = context.RuntimeCapabilities.GetRequired<RuntimeWorkspaceBinding>();
            found = (ExecuteCommandPermissionWorkspaceScope.From(workspace, workspace.WorkingDirectory, process), process.EnvironmentId);
            return Task.FromResult<object?>("ok");
        }, new() { Name = "Probe", Description = "Reads the bindings." });
        await using var runtime = await BuildAsync(environment, new Script(Call("Probe", new { })), agent.WithNativeFunction(probe));
        await RunAsync(runtime);
        return Assert.NotNull(found);
    }

    // A subscriber is called on its own task, so it can get an event after the run that caused it has ended.
    private static async Task ArrivedAsync<T>(System.Collections.Concurrent.ConcurrentQueue<T> events, int count = 1)
    {
        for (var wait = System.Diagnostics.Stopwatch.StartNew(); events.Count < count && wait.Elapsed < TimeSpan.FromSeconds(10);)
            await Task.Delay(10);
    }

    /// <summary>The turn that reports background work a restart interrupted is limited like the run that started the work.</summary>
    [RequiresBubblewrapTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ATurnThatReportsWorkAfterARestart_KeepsTheLimitsAndThePlaceOfItsRun(bool limited, bool elsewhere)
    {
        var disk = Path.Combine(_root.FullName, "disk");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = HPDAIFunctionFactory.Create(async (_, _, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return "done";
        }, new() { Name = "Wait", Description = "Waits.", ReadOnly = true, Replay = ReplayPolicy.Idempotent });
        ScriptedCall[] calls =
        [
            Call("WriteFile", new { path = "before.txt", content = "x" }),
            Call(HPD.Agent.ToolGraph.ToolGraphTool.Name, new
            {
                arguments = new
                {
                    steps = (object[])[
                        new { id = "wait", call = "Wait", args = new { } },
                        .. limited ? (object[])[] : [new { id = "write", call = "WriteFile", args = new { path = "during.txt", content = "x" }, after = new[] { "wait" } }]]
                },
                invocation = new { mode = "background" }
            })
        ];
        Task<AgentRuntime> OpenAsync(string sessions, Script model) => new AgentRuntimeBuilder(ScriptedProvider.Composition(model))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithFileSessionStore(sessions)
            .WithPermissions(AuthorizationMode.Bypass)
            .WithEnvironment(new LocalEnvironment(_project))
            .AddEnvironment("docs", new LocalEnvironment(_docs))
            .AddAgent("coder", Coder().UseEnvironment("default").WithNativeFunction(wait).WithToolGraph().WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test"))
            .BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        ThreadKey thread;
        var first = await OpenAsync(Path.Combine(_root.FullName, "sessions"), new Script(calls));
        await using (first)
        {
            thread = (await first.CreateSessionAsync()).Key;
            await first.RunAsync("Go.", thread.SessionId, cancellationToken: timeout.Token,
                runConfig: limited ? new() { Environment = new() { Files = AgentFileAccess.ReadOnly } }
                    : elsewhere ? new() { Environment = new() { Name = "docs" } } : null);
            await entered.Task.WaitAsync(timeout.Token);
            // What another process would find if this one stopped now. A claim would only end with its lease.
            foreach (var file in Directory.EnumerateFiles(Path.Combine(_root.FullName, "sessions"), "*", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(file) == "claim.json") continue;
                var copy = Path.Combine(disk, Path.GetRelativePath(Path.Combine(_root.FullName, "sessions"), file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
            release.SetResult();
        }

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Script([.. calls, Call("WriteFile", new { path = "after.txt", content = "x" })]);
        await using var second = await OpenAsync(disk, model);
        using var onEnd = second.Subscribe<MessageTurnFinishedEvent>(_ => ended.TrySetResult());
        await second.RestoreThreadAsync(thread.SessionId, thread.ThreadId, cancellationToken: timeout.Token);
        await ended.Task.WaitAsync(timeout.Token);

        Assert.Equal(3, model.Results.Count);
        string[] written = limited ? [] : ["after.txt", "before.txt", "during.txt"];
        Assert.Equal(elsewhere ? [] : written, Files(_project));
        Assert.Equal(elsewhere ? written : [], Files(_docs));
    }

    private static AgentConfig Coder() => new AgentConfig { Name = "coder" }.WithToolHarness<CodingToolHarness>();

    private Task<AgentRuntime> BuildAsync(IAgentEnvironment? environment, Script model, AgentConfig agent, IAgentStore? store = null,
        Action<AgentRuntimeBuilder>? configure = null)
    {
        var builder = new AgentRuntimeBuilder(ScriptedProvider.Composition(model))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithRuntimeId("runtime-1")
            .WithPermissions(AuthorizationMode.Bypass)
            .AddAgent("coder", Scripted(agent), isDefault: true);
        configure?.Invoke(builder);
        if (environment is not null) builder.WithEnvironment(environment);
        if (store is not null) builder.WithAgentStore(store);
        return builder.BuildAsync();
    }

    private static AgentConfig Scripted(AgentConfig agent)
    {
        agent.MaxAgenticIterations = 8;
        return agent.WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test");
    }

    private static async Task RunAsync(AgentRuntime runtime, AgentRunConfig? run = null, string? agent = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, agentId: agent, runConfig: run, cancellationToken: timeout.Token);
    }

    private static ScriptedCall Call(string tool, object args) => new(tool, args);

    private static ScriptedCall Command(string command) => new("ExecuteCommand", new { request = new { action = "run", command = command + "; echo ran" } });

    private sealed record ScriptedCall(string Tool, object Args);

    /// <summary>A model that opens the coding harness, makes its calls in order and ends.</summary>
    private sealed class Script(params ScriptedCall[] calls) : IChatClient
    {
        private readonly List<string> _results = [];
        private ScriptedCall[] _calls = calls;
        private int _round;

        internal ScriptedCall[] Child { get; init; } = [];
        internal List<string> Results => _results;
        internal List<string> ChildResults { get; } = [];

        /// <summary>The text of every message of each request.</summary>
        internal List<string> Requests { get; } = [];

        /// <summary>Called with the number of requests so far, before one is answered.</summary>
        internal Func<int, Task>? OnRequest { get; set; }

        internal void Restart(params ScriptedCall[] next)
        {
            _calls = next;
            _round++;
            _results.Clear();
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Requests.Add(string.Join('\n', messages.SelectMany(message => message.Contents).OfType<TextContent>().Select(text => text.Text)));
            if (OnRequest is { } onRequest) await onRequest(Requests.Count);
            var tools = options?.Tools?.OfType<AIFunction>().Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal) ?? [];
            var child = tools.Contains("Parent");
            var (plan, collected) = child ? (Child, ChildResults) : (_calls, _results);
            var results = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToDictionary(result => result.CallId);

            for (var index = 0; index < plan.Length; index++)
            {
                if (results.TryGetValue($"call-{_round}-{index}", out var result))
                {
                    if (collected.Count == index) collected.Add(result.Result?.ToString() ?? "");
                    continue;
                }

                if (tools.Contains(plan[index].Tool))
                    yield return Update($"call-{_round}-{index}", plan[index].Tool, plan[index].Args);
                else if (!messages.Last().Contents.OfType<FunctionResultContent>().Any(last => last.CallId.StartsWith("open", StringComparison.Ordinal)))
                    // The harness closes after each turn.
                    yield return Update($"open-{results.Count}", nameof(CodingToolHarness), new { });
                else
                    yield return Text("no tool " + plan[index].Tool);
                yield break;
            }

            yield return child && !results.ContainsKey("complete")
                ? Update("complete", "Parent", new { request = new { action = "complete", report = "done" } })
                : Text("done");
        }

        private static ChatResponseUpdate Update(string id, string name, object args) => new()
        {
            Contents = [new FunctionCallContent(id, name,
                JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))],
            FinishReason = ChatFinishReason.ToolCalls
        };

        private static ChatResponseUpdate Text(string text) => new() { Contents = [new TextContent(text)], FinishReason = ChatFinishReason.Stop };

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Hands out other sandboxes from the moment it is told to, as an environment does whose container ended.</summary>
    private sealed class LosableEnvironment(IAgentEnvironment inner) : IAgentEnvironment
    {
        private Session? _session;
        public EnvironmentFeatures Features => inner.Features;

        internal async Task ReplaceAsync()
        {
            await _session!.Inner.DisposeAsync();
            _session.Inner = await inner.OpenAsync(new EnvironmentOpenRequest { RuntimeId = "again" });
        }

        public async ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default) =>
            _session = new Session(await inner.OpenAsync(request, cancellationToken));

        private sealed class Session(IEnvironmentSession first) : IEnvironmentSession
        {
            internal IEnvironmentSession Inner { get; set; } = first;
            public string Id { get; } = first.Id;
            public EnvironmentHealth Health => Inner.Health;
            public ValueTask<IAgentEnvironmentAccess> ForAgentAsync(AgentEnvironmentSettings settings, CancellationToken cancellationToken = default) =>
                Inner.ForAgentAsync(settings, cancellationToken);
            public ValueTask DisposeAsync() => Inner.DisposeAsync();
        }
    }

    private sealed class CountingEnvironment(IAgentEnvironment inner) : IAgentEnvironment
    {
        internal List<IEnvironmentSession> Sessions { get; } = [];
        internal List<string> RuntimeIds { get; } = [];
        public EnvironmentFeatures Features => inner.Features;

        public async ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default)
        {
            var session = await inner.OpenAsync(request, cancellationToken);
            Sessions.Add(session);
            RuntimeIds.Add(request.RuntimeId);
            return session;
        }
    }
}
