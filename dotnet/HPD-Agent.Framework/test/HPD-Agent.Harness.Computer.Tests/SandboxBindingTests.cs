using FluentAssertions;
using HPD.Agent.Middleware;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Sandbox;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// The two runtime capabilities a desktop sandbox publishes: the desktop itself (<see cref="RuntimeDesktopBinding"/>,
/// for any harness) and the computer harness's view of it (<see cref="RuntimeComputerBinding"/>).
/// </summary>
public sealed class SandboxBindingTests
{
    [Fact]
    public void Without_a_sandbox_the_desktop_says_how_to_get_one()
    {
        var binding = SandboxDesktopMiddleware.Publish(new Registry());
        binding.Session.Should().BeNull();
        var act = () => binding.AppIsolation;
        act.Should().Throw<InvalidOperationException>().WithMessage("*no sandbox session*WithSandbox*");
    }

    [Fact]
    public void The_desktop_finds_the_sandbox_published_after_it()
    {
        var registry = new Registry();
        var binding = SandboxDesktopMiddleware.Publish(registry);   // the desktop middleware ran first
        registry.Set<ISandboxSession>(new FakeSession(MacSession));  // then the sandbox's
        binding.Session.Should().NotBeNull();
        binding.AppIsolation.Mode.Should().Be(ProcessIsolationMode.Isolated, "an app on the desktop keeps the unit's policy");
        binding.ClientIsolation.Mode.Should().Be(ProcessIsolationMode.Disabled, "a client in an account's session reads the apps unconfined");
        binding.ClientIsolation.Interactive.SessionAccount.Should().Be("hpdagent");
    }

    [Fact]
    public async Task An_app_starts_on_the_desktop_under_the_units_policy_and_a_client_under_the_client_policy()
    {
        var processes = new RecordingProcesses();
        var registry = new Registry();
        registry.Set<ISandboxSession>(new FakeSession(MacSession, processes));
        var binding = SandboxDesktopMiddleware.Publish(registry);

        await binding.StartAppAsync(["/apps/editor", "--new"], new Dictionary<string, string?> { ["LANG"] = "C" });
        await binding.StartClientAsync(["/opt/recorder"]);

        processes.Started.Should().HaveCount(2);
        var app = processes.Started[0];
        app.Command.FileName.Should().Be("/apps/editor");
        app.Command.Arguments.Should().Equal("--new");
        app.Command.Environment["LANG"].Should().Be("C");
        app.Isolation.Mode.Should().Be(ProcessIsolationMode.Isolated);
        app.Policy.AllowBackground.Should().BeTrue();
        app.Io.StandardOutput.Capture.Should().BeFalse("an app's output is streamed, not kept");
        processes.Started[1].Isolation.Mode.Should().Be(ProcessIsolationMode.Disabled);
    }

    [Fact]
    public async Task The_computer_starts_its_helper_once_per_session_on_first_use()
    {
        var starts = 0;
        await using var middleware = new SandboxComputerMiddleware(new ComputerBindingOptions("/opt/hpd/hpd-computer-helper"),
            async (_, _) => { Interlocked.Increment(ref starts); return (await RemoteTests.ConnectAsync()).Desktop; });
        var session = new FakeSession(MacSession);

        var turn1 = new Registry();
        turn1.Set<ISandboxSession>(session);
        var first = middleware.Publish(turn1);
        starts.Should().Be(0, "publishing starts nothing");
        first.IsStarted.Should().BeFalse();

        var desktop = await first.GetAsync();
        (await desktop.Accessibility!.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows.Should().ContainSingle();
        first.IsStarted.Should().BeTrue();

        var turn2 = new Registry();
        turn2.Set<ISandboxSession>(session);
        (await middleware.Publish(turn2).GetAsync()).Should().BeSameAs(desktop, "the next turn of the session reuses the helper");

        var other = new Registry();
        other.Set<ISandboxSession>(new FakeSession(MacSession));
        (await middleware.Publish(other).GetAsync()).Should().NotBeSameAs(desktop, "another sandbox session gets its own");
        starts.Should().Be(2);
    }

    [Fact]
    public async Task A_failed_start_is_reported_and_tried_again_next_time()
    {
        var attempts = 0;
        await using var middleware = new SandboxComputerMiddleware(new ComputerBindingOptions("/x/helper"),
            async (_, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1) throw new IOException("the helper did not answer hello");
                return (await RemoteTests.ConnectAsync()).Desktop;
            });
        var registry = new Registry();
        registry.Set<ISandboxSession>(new FakeSession(MacSession));
        var binding = middleware.Publish(registry);

        await binding.Invoking(b => b.GetAsync()).Should().ThrowAsync<IOException>().WithMessage("*hello*");
        (await binding.GetAsync()).Accessibility.Should().NotBeNull();
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task Without_a_sandbox_the_computer_says_how_to_get_one()
    {
        await using var middleware = new SandboxComputerMiddleware(new ComputerBindingOptions("/x/helper"),
            (_, _) => throw new InvalidOperationException("not reached"));
        await middleware.Publish(new Registry()).Invoking(b => b.GetAsync()).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*no sandbox session*");
    }

    [Fact]
    public async Task Disposing_the_middleware_stops_the_helpers()
    {
        RemoteDesktop? started = null;
        var middleware = new SandboxComputerMiddleware(new ComputerBindingOptions("/x/helper"),
            async (_, _) => started = (await RemoteTests.ConnectAsync()).Desktop);
        var registry = new Registry();
        registry.Set<ISandboxSession>(new FakeSession(MacSession));
        var binding = middleware.Publish(registry);
        await binding.GetAsync();

        await middleware.DisposeAsync();
        started!.Closed.Should().NotBeNull("the helper's connection is closed");
        await binding.Invoking(b => b.GetAsync()).Should().ThrowAsync<ObjectDisposedException>();
    }

    private static readonly ProcessIsolationPolicy MacSession = ProcessIsolationPolicy.Default with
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
