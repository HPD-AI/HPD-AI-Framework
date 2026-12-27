using FluentAssertions;
using HPD.Agent.Middleware;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Sandbox;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// The computer harness's plumbing: registering <see cref="ComputerToolHarness"/> brings its agent resource
/// (<see cref="ComputerDesktops"/>), which starts the helper on a sandbox's desktop; and the desktop helpers any
/// harness can use (<see cref="SandboxDesktopProcesses"/>).
/// </summary>
public sealed class SandboxBindingTests
{
    [Fact]
    public void By_default_Act_alone_is_offered_others_are_added_and_the_first_look_reads_the_settings_from_the_definition()
    {
        static AgentConfig With(ComputerHarnessConfig settings) => new AgentConfig { Name = "computer" }.WithToolHarness<ComputerToolHarness>(o => o.Configure(settings));
        static string[] Offered(AgentConfig? config)
        {
            static Microsoft.Extensions.AI.AITool Tool(string name, string harness) => HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult<object?>(null),
                new HPDAIFunctionFactoryOptions { Name = name, AdditionalProperties = new() { ["ToolHarnessName"] = harness } });
            List<Microsoft.Extensions.AI.AITool> tools = [Tool("Observe", "ComputerToolHarness"), Tool("Act", "ComputerToolHarness"), Tool("Capture", "ComputerToolHarness"), Tool("Capture", "Camera")];
            ComputerDesktops.HideLooking(tools, ComputerHarnessConfig.Offered(config));
            return [.. tools.Select(t => $"{t.AdditionalProperties["ToolHarnessName"]}.{t.Name}")];
        }

        string[] all = ["ComputerToolHarness.Observe", "ComputerToolHarness.Act", "ComputerToolHarness.Capture", "Camera.Capture"];
        var automatic = new ComputerHarnessConfig { Opening = OpeningView.Text, HelperPath = "/x/helper" };
        Offered(With(automatic)).Should().Equal("ComputerToolHarness.Act", "Camera.Capture");
        Offered(With(automatic).WithTool<ComputerToolHarness>("Act").WithTool<ComputerToolHarness>("Capture")).Should().Equal(["ComputerToolHarness.Act", "ComputerToolHarness.Capture", "Camera.Capture"], "what the definition names is not taken away");
        Offered(new AgentConfig { Name = "plain" }.WithToolHarness<ComputerToolHarness>()).Should().Equal("ComputerToolHarness.Act", "Camera.Capture");
        Offered(With(new ComputerHarnessConfig { OfferObserve = true })).Should().Equal("ComputerToolHarness.Observe", "ComputerToolHarness.Act", "Camera.Capture");
        Offered(With(new ComputerHarnessConfig { OfferCapture = true })).Should().Equal("ComputerToolHarness.Act", "ComputerToolHarness.Capture", "Camera.Capture");
        Offered(With(new ComputerHarnessConfig { AutomaticView = false })).Should().Equal(all);
        Offered(new AgentConfig { Name = "none" }).Should().Equal(all);

        ComputerHarnessConfig.In(With(automatic)).Should().Be(automatic);
        ComputerHarnessConfig.In(new AgentConfig { Name = "plain" }.WithToolHarness<ComputerToolHarness>()).Should().Be(new ComputerHarnessConfig());
        ComputerHarnessConfig.In(new AgentConfig { Name = "none" }).Should().BeNull();
        Settings.Describe<ComputerHarnessConfig>().Should().NotBeNull();
        ComputerHarnessConfig.Members.Should().NotContain(m => m.RunSettable, "the first look reads the definition, so a run must not be able to say otherwise");
    }

    [Fact]
    public async Task Registering_the_harness_is_all_it_takes_to_get_its_desktop_resource()
    {
        await using var runtime = await new AgentRuntimeBuilder().BuildAsync();
        var config = new AgentConfig { Name = "computer" }.WithToolHarness<ComputerToolHarness>();
        var build = new AgentInstanceBuilder(config, runtime, "computer", sourceDirectory: null);
        build.ResolveConfigToolHarnesses();

        var factory = build._selectedToolHarnessFactories.Should().ContainSingle(f => f.Name == nameof(ComputerToolHarness)).Subject;
        var resource = factory.AgentResources.Should().ContainSingle().Subject;
        resource.ResourceType.Should().Be(typeof(ComputerDesktops));
        resource.Factory().Should().BeOfType<ComputerDesktops>().And.BeAssignableTo<IAgentMiddleware>(
            "the resource joins the agent's pipeline, so the agent's stop reaches it");
        var observe = factory.FunctionDeclarations!.Should().ContainSingle(f => f.FunctionName == nameof(ComputerToolHarness.Observe)).Subject;
        observe.ActionNames.Should().BeEquivalentTo(["windows", "tree", "find", "read", "text", "table", "wait", "clipboard"]);
        factory.FunctionDeclarations!.Should().ContainSingle(f => f.FunctionName == nameof(ComputerToolHarness.Act));
    }

    [Fact]
    public void The_harness_settings_become_the_binding_options()
    {
        var options = new ComputerHarnessConfig { HelperPath = "/opt/hpd/bin/hpd-computer-helper", StartTimeout = TimeSpan.FromSeconds(5) }.ToBindingOptions();
        options.HelperPath.Should().Be("/opt/hpd/bin/hpd-computer-helper");
        options.StartTimeout.Should().Be(TimeSpan.FromSeconds(5));
        new ComputerHarnessConfig().ToBindingOptions().HelperPath.Should().BeNull("by default the helper is found where the sandbox can reach it");
    }

    [Fact]
    public void Without_a_sandbox_the_desktop_says_how_to_get_one()
    {
        var act = () => ComputerDesktops.RequireSession(new Registry());
        act.Should().Throw<InvalidOperationException>().WithMessage("*no sandbox session*WithSandbox*");
    }

    [Fact]
    public async Task An_app_starts_on_the_desktop_under_the_units_policy_and_a_client_under_the_client_policy()
    {
        var processes = new RecordingProcesses();
        var session = new FakeSession(MacSession, processes);

        await SandboxDesktopProcesses.StartAppAsync(session, ["/apps/editor", "--new"], new Dictionary<string, string?> { ["LANG"] = "C" });
        await SandboxDesktopProcesses.StartClientAsync(session, ["/opt/recorder"]);

        processes.Started.Should().HaveCount(2);
        var app = processes.Started[0];
        app.Command.FileName.Should().Be("/apps/editor");
        app.Command.Arguments.Should().Equal("--new");
        app.Command.Environment["LANG"].Should().Be("C");
        app.Isolation.Mode.Should().Be(ProcessIsolationMode.Isolated, "an app on the desktop keeps the unit's policy");
        app.Policy.AllowBackground.Should().BeTrue();
        app.Io.StandardOutput.Capture.Should().BeFalse("an app's output is streamed, not kept");
        var client = processes.Started[1];
        client.Isolation.Mode.Should().Be(ProcessIsolationMode.Disabled, "a client in an account's session reads the apps unconfined");
        client.Isolation.Interactive.SessionAccount.Should().Be("hpdagent");
    }

    [Fact]
    public async Task The_computer_starts_its_helper_once_per_session_on_first_use()
    {
        var starts = 0;
        await using var desktops = new ComputerDesktops(
            async (_, _, _) => { Interlocked.Increment(ref starts); return (await RemoteTests.ConnectAsync()).Desktop; });
        var session = new FakeSession(MacSession);
        starts.Should().Be(0, "creating the resource starts nothing");
        desktops.IsStarted(session).Should().BeFalse();

        var desktop = await desktops.GetAsync(session);
        (await desktop.Accessibility!.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows.Should().ContainSingle();
        desktops.IsStarted(session).Should().BeTrue();

        (await desktops.GetAsync(session)).Should().BeSameAs(desktop, "the next turn of the session reuses the helper");
        (await desktops.GetAsync(new FakeSession(MacSession))).Should().NotBeSameAs(desktop, "another sandbox session gets its own");
        starts.Should().Be(2);
    }

    [Fact]
    public async Task A_failed_start_is_reported_and_tried_again_next_time()
    {
        var attempts = 0;
        await using var desktops = new ComputerDesktops(
            async (_, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1) throw new IOException("the helper did not answer hello");
                return (await RemoteTests.ConnectAsync()).Desktop;
            });
        var session = new FakeSession(MacSession);

        await desktops.Invoking(d => d.GetAsync(session)).Should().ThrowAsync<IOException>().WithMessage("*hello*");
        (await desktops.GetAsync(session)).Accessibility.Should().NotBeNull();
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task The_start_gets_the_options_it_was_asked_with()
    {
        ComputerBindingOptions? seen = null;
        await using var desktops = new ComputerDesktops(
            async (_, options, _) => { seen = options; return (await RemoteTests.ConnectAsync()).Desktop; });
        await desktops.GetAsync(new FakeSession(MacSession), new ComputerHarnessConfig { HelperPath = "/x/helper" }.ToBindingOptions());
        seen!.HelperPath.Should().Be("/x/helper");
    }

    [Fact]
    public async Task Stopping_the_agent_stops_the_helpers_and_disposing_ends_the_resource()
    {
        RemoteDesktop? started = null;
        var desktops = new ComputerDesktops(async (_, _, _) => started = (await RemoteTests.ConnectAsync()).Desktop);
        var session = new FakeSession(MacSession);
        await desktops.GetAsync(session);

        await desktops.AfterStoppedAsync(null!, CancellationToken.None);
        started!.Closed.Should().NotBeNull("the helper's connection is closed");
        desktops.IsStarted(session).Should().BeFalse();

        await desktops.DisposeAsync();
        await desktops.Invoking(d => d.GetAsync(session)).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task A_session_whose_helper_ends_is_forgotten_and_gets_a_new_helper_when_asked_again()
    {
        var helpers = new List<(RemoteDesktop Desktop, System.IO.Pipelines.Pipe Out)>();
        await using var desktops = new ComputerDesktops(async (_, _, _) =>
        {
            var helper = await ExitableHelperAsync();
            lock (helpers) helpers.Add(helper);
            return helper.Desktop;
        });
        var session = new FakeSession(MacSession);
        var first = await desktops.GetAsync(session);
        desktops.Count.Should().Be(1);

        await helpers[0].Out.Writer.CompleteAsync();          // the helper exits (its unit stopped): its stdout closes
        await first.Ended.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => desktops.Count == 0);
        first.Closed.Should().NotBeNull();
        desktops.IsStarted(session).Should().BeFalse("the entry, and the session with it, is not kept");

        var second = await desktops.GetAsync(session);
        second.Should().NotBeSameAs(first, "asked again, the session gets a new helper");
        (await second.Accessibility!.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows.Should().ContainSingle();
    }

    [Fact]
    public async Task A_new_helper_keeps_the_sessions_refs_and_replays_and_no_desktop_reuses_a_number()
    {
        await using var desktops = new ComputerDesktops(async (_, _, _) => (await ExitableHelperAsync()).Desktop);
        ElementIdentity Element(string native) => new(new WindowId("w"), native, new Dictionary<string, string>());
        var session = new FakeSession(MacSession);
        var first = await desktops.GetSessionAsync(session);
        var (w1, e1) = (first.Refs.Window(new WindowId("w")), first.Refs.Element(Element("save")));
        var done = new ActResult { Ok = true, Completed = 1, Total = 1, NotAttempted = 0, InputEmitted = true, Steps = [] };
        first.Act.Replay.Keep("call-1", done);
        await first.Desktop.DisposeAsync();

        var second = await desktops.GetSessionAsync(session);
        second.Should().NotBeSameAs(first);
        second.Refs.TryWindow(w1, out var window).Should().BeTrue();
        window.Should().Be(new WindowId("w"));
        second.Refs.LookUp(e1, out var save).Should().Be(RefLookup.Found);
        save.NativeId.Should().Be("save", "the ref still names what the model saw");
        second.Refs.Element(Element("delete")).Should().NotBe(e1);
        second.Act.Replay.Find("call-1", out var kept).Should().Be(ReplayLookup.Stored, "a call delivered again after the restart must not run twice");
        kept.Should().BeSameAs(done);

        var other = await desktops.GetSessionAsync(new FakeSession(MacSession));
        other.Refs.LookUp(e1, out _).Should().Be(RefLookup.Expired, "a ref of another desktop is refused, not read as one of this one");
        other.Refs.TryWindow(w1, out _).Should().BeFalse();
        other.Refs.Element(Element("delete")).Should().NotBe(e1);
        other.Refs.Window(new WindowId("w")).Should().NotBe(w1);
    }

    [Fact]
    public async Task An_ended_helper_is_not_handed_out_even_before_it_is_forgotten()
    {
        var starts = 0;
        RemoteDesktop? ended = null;
        await using var desktops = new ComputerDesktops(async (_, _, _) =>
        {
            if (Interlocked.Increment(ref starts) > 1) return (await RemoteTests.ConnectAsync()).Desktop;
            var helper = await ExitableHelperAsync();
            return ended = helper.Desktop;
        });
        var session = new FakeSession(MacSession);
        await desktops.GetAsync(session);
        await ended!.DisposeAsync();                            // Closed is set at once; Forget may not have run yet

        (await desktops.GetAsync(session)).Should().NotBeSameAs(ended);
        starts.Should().Be(2);
    }

    /// <summary>A helper over in-memory pipes whose stdout the test can close, as an exiting process would.</summary>
    private static async Task<(RemoteDesktop Desktop, System.IO.Pipelines.Pipe Out)> ExitableHelperAsync()
    {
        var toServer = new System.IO.Pipelines.Pipe();
        var toClient = new System.IO.Pipelines.Pipe();
        _ = Task.Run(() => new RemoteDesktopServer(new RemoteTests.FakeA11y(), null, null)
            .RunAsync(toServer.Reader.AsStream(), toClient.Writer.AsStream()));
        var desktop = await RemoteDesktop.ConnectAsync(toClient.Reader.AsStream(), toServer.Writer.AsStream(), Deadline.After(TimeSpan.FromSeconds(5)));
        return (desktop, toClient);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > until) throw new TimeoutException("the condition did not hold within 5 s");
            await Task.Delay(20);
        }
    }

    internal static readonly ProcessIsolationPolicy MacSession = ProcessIsolationPolicy.Default with
    {
        Mode = ProcessIsolationMode.Isolated,
        Interactive = ProcessInteractivePolicy.Default with { SessionAccount = "hpdagent" },
    };

    private sealed class Registry : IRuntimeCapabilityRegistry
    {
        private readonly Dictionary<Type, object> _items = [];
        public bool IsSealed => false;
        public void Set<T>(T capability) where T : notnull => _items[typeof(T)] = capability;
        public bool TryGet<T>(out T capability) where T : notnull
        {
            var found = _items.TryGetValue(typeof(T), out var value);
            capability = found ? (T)value! : default!;
            return found;
        }
        public T GetRequired<T>() where T : notnull => TryGet<T>(out var c) ? c : throw new InvalidOperationException(typeof(T).Name);
        public void Seal() { }
    }

    internal sealed class FakeSession(ProcessIsolationPolicy isolation, IProcessProvider? processes = null,
        SandboxEnforcementLocation location = SandboxEnforcementLocation.Host) : ISandboxSession
    {
        public SandboxEnforcementLocation EnforcementLocation => location;
        public RuntimeProcessExecutionBinding Execution { get; } = new()
        {
            EnvironmentId = "test",
            EnvironmentRevision = 1,
            ProcessProvider = processes ?? new RecordingProcesses(),
            ExecutionTarget = new TargetHandle<ExecutionUnit>(
                new TargetRoute { Kind = new TargetKind("test.unit"), Scope = new ResourceScope("test"), ProviderId = new ProviderId("test") },
                TargetHandleLifetime.LiveCapability, TargetHandleAuthority.Control, ProviderGeneration: 0),
            Isolation = isolation,
        };
        public RuntimeWorkspaceBinding Workspace => throw new NotSupportedException();
        public SandboxBackendCapabilities Capabilities => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingProcesses : IProcessProvider
    {
        public List<ProcessInvocationSpec> Started { get; } = [];
        public ProviderId ProviderId => new("test");
        public ValueTask<IProcessInvocationHandle> StartAsync(ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default)
        {
            Started.Add(spec);
            return ValueTask.FromResult<IProcessInvocationHandle>(null!);
        }
        public ValueTask<ProcessInvocationResult> RunAsync(ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask SignalAsync(TargetHandle<ProcessInvocation> process, ProcessSignal signal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask ResizeTerminalAsync(TargetHandle<ProcessInvocation> process, TerminalSpec size, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<ProcessInvocationResult> WaitAsync(TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

/// <summary>The apps a host lets the agent open come from its configuration, as data the model never supplies.</summary>
public class DesktopAppSettingsTests
{
    [Fact]
    public void Declared_apps_read_from_configuration_json()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""{ "apps": [ { "name": "Editor", "command": ["/usr/bin/gedit", "--new-window"] } ] }""");
        var config = HPD.Agent.Settings.FromJson<ComputerHarnessConfig>(doc.RootElement);
        config.Apps.Should().ContainSingle();
        config.Apps[0].Name.Should().Be("Editor");
        config.Apps[0].Command.Should().Equal("/usr/bin/gedit", "--new-window");
    }

    [Fact]
    public void An_unknown_member_of_an_app_is_refused()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""{ "apps": [ { "name": "x", "command": ["/bin/true"], "shell": "rm -rf /" } ] }""");
        var read = () => HPD.Agent.Settings.FromJson<ComputerHarnessConfig>(doc.RootElement);
        read.Should().Throw<Exception>();
    }
}
