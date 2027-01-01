namespace HPD.Environment.HostProcess.Tests.Workspaces;

using System.Collections.Concurrent;
using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;

/// <summary>
/// The provider-neutral process supervisor (sandbox-unit proposal §4.5), driven against real host processes.
/// Isolation is disabled here because the subject is supervision, not confinement.
/// </summary>
public sealed class SandboxProcessSupervisorTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hpd-processes", Guid.NewGuid().ToString("N"));
    private HostProcessProviderModule _module = null!;
    private InMemoryEnvironmentRuntime _runtime = null!;
    private TargetHandle<ExecutionUnit> _target;
    private ResourceRef<ExecutionUnit> _unit;

    private static ProcessIsolationPolicy Isolation { get; } = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Disabled };

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _module = new HostProcessProviderModule();
        var registry = new EnvironmentProviderRegistry();
        registry.RegisterModule(_module);
        _runtime = new InMemoryEnvironmentRuntime(registry);
        var host = await _runtime.EnsureHostAsync(new RuntimeHostSpec
        {
            PreferredProvider = HostProcessProviderDescriptor.ProviderId,
            Platform = HostProcessProviderDescriptor.CurrentPlatform(),
        });
        var unit = await _runtime.EnsureExecutionUnitAsync(new ExecutionUnitSpec
        {
            PreferredHost = new ResourceRef<RuntimeHost>(host.Metadata.Id, host.Metadata.Scope, host.Metadata.Generation),
        });
        _target = unit.Status.Handle!.Value;
        _unit = new ResourceRef<ExecutionUnit>(unit.Metadata.Id, unit.Metadata.Scope, unit.Metadata.Generation);
    }

    public async Task DisposeAsync()
    {
        await _runtime.DeleteExecutionUnitAsync(_unit);
        await _runtime.DeleteHostAsync();
        await _module.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string Log => Path.Combine(_root, "log");

    private SandboxProcessRequest Sh(string name, string script, Action<SandboxProcessRequest>? _ = null) => new()
    {
        Name = name,
        Command = ["/bin/sh", "-c", script],
        Environment = new Dictionary<string, string> { ["LOG"] = Log, ["ROOT"] = _root },
    };

    private Task<SandboxProcessSupervisor> StartAsync(params SandboxProcessRequest[] processes) =>
        SandboxProcessSupervisor.StartAsync(_module.ProcessProvider, _target, Isolation, processes);

    [SkippableFact]
    public async Task AProcessWhosePipeNobodyReads_Waits_AndCanStillBeStopped()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a POSIX shell.");

        await using var supervisor = await StartAsync(
            Sh("much", "head -c 100000000 /dev/zero; touch \"$LOG\"") with { Pipe = true, Restart = SandboxProcessRestart.Never });
        await Task.Delay(1000);
        File.Exists(Log).Should().BeFalse("it has to wait for its reader");
        var time = System.Diagnostics.Stopwatch.StartNew();
        await supervisor.StopAsync();

        time.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
        supervisor.Processes.Should().ContainSingle().Which.State.Should().Be(SandboxProcessState.Stopped);
    }

    [SkippableFact]
    public async Task AProcessWhosePipeWasClosed_GoesOn_AndWhatItWroteLastIsStillRead()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a POSIX shell.");

        await using var supervisor = await StartAsync(
            Sh("closed", "cat > /dev/null; head -c 20000000 /dev/zero; touch \"$LOG\"; sleep 30") with { Pipe = true },
            Sh("last", "read x; printf goodbye") with { Pipe = true, Restart = SandboxProcessRestart.Never });
        await supervisor.OpenPipe("closed").DisposeAsync();
        for (var wait = System.Diagnostics.Stopwatch.StartNew(); !File.Exists(Log) && wait.Elapsed < TimeSpan.FromSeconds(20);)
            await Task.Delay(20);
        File.Exists(Log).Should().BeTrue("what it writes is dropped");

        await using var pipe = supervisor.OpenPipe("last");
        await pipe.WriteAsync("\n"u8.ToArray());
        for (var wait = System.Diagnostics.Stopwatch.StartNew(); supervisor.Processes[1].State != SandboxProcessState.Stopped && wait.Elapsed < TimeSpan.FromSeconds(20);)
            await Task.Delay(20);
        (await new StreamReader(pipe).ReadToEndAsync()).Should().Be("goodbye");
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(80, 80)]
    public async Task PortsThatCannotBe_AreRefusedBeforeAnythingStarts(params int[] ports)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a POSIX shell.");

        var refused = await Assert.ThrowsAsync<SandboxRequestException>(() => StartAsync(Sh("web", "touch \"$LOG\"; sleep 30") with { Ports = ports }));

        refused.Code.Should().Be(SandboxErrorCodes.RequestInvalid);
        File.Exists(Log).Should().BeFalse();
    }

    [SkippableFact]
    public async Task AProcessOutsideASandbox_CannotOfferPorts()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a POSIX shell.");

        var refused = await Assert.ThrowsAsync<SandboxRequestException>(() => StartAsync(Sh("web", "sleep 30") with { Ports = [9515] }));

        refused.Code.Should().Be(SandboxErrorCodes.CapabilityUnsupported);
    }

    private static async Task Eventually(Func<bool> condition, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not reached");
            await Task.Delay(50);
        }
    }

    [SkippableFact]
    public async Task Processes_start_in_order_each_gated_on_readiness_and_stop_in_reverse()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX shell processes.");
        const string loop = "trap 'echo \"$NAME stopped\" >> \"$LOG\"; exit 0' TERM; echo \"$NAME started\" >> \"$LOG\"; ";
        var display = Sh("display", loop + "sleep 1; touch \"$ROOT/display.ready\"; while :; do sleep 0.1; done") with
        {
            ReadinessCommand = ["/bin/sh", "-c", "test -f \"$ROOT/display.ready\""],
            ReadinessTimeout = TimeSpan.FromSeconds(10),
        };
        display = display with { Environment = new Dictionary<string, string>(display.Environment) { ["NAME"] = "display" } };
        var helper = Sh("helper", loop + "while :; do sleep 0.1; done");
        helper = helper with { Environment = new Dictionary<string, string>(helper.Environment) { ["NAME"] = "helper" } };

        await using var supervisor = await StartAsync(display, helper);
        supervisor.Processes.Select(s => s.State).Should().Equal(SandboxProcessState.Ready, SandboxProcessState.Ready);
        File.Exists(Path.Combine(_root, "display.ready")).Should().BeTrue("the helper starts only once the display is ready");

        await supervisor.StopAsync();
        File.ReadAllLines(Log).Should().Equal("display started", "helper started", "helper stopped", "display stopped");
        supervisor.Processes.Select(s => s.State).Should().AllBeEquivalentTo(SandboxProcessState.Stopped);
    }

    [SkippableFact]
    public async Task A_crashing_process_restarts_up_to_its_limit_then_fails_session_start()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX shell processes.");
        var changes = new ConcurrentQueue<SandboxProcessStatus>();
        // Never ready: without a readiness check a process counts as ready once it has stayed up 500 ms, and on a
        // slow runner the sandboxed crash can take longer than that to start and exit (CI did once), which makes
        // the session start succeed before the restarts run out. The restart limit is what this test is about.
        var crash = Sh("crash", "echo run >> \"$LOG\"; exit 3") with { MaxRestarts = 2, ReadinessCommand = ["/bin/sh", "-c", "exit 1"] };
        var act = async () => await StartAsync(crash);
        (await act.Should().ThrowAsync<SandboxRequestException>()).Which.Code.Should().Be(SandboxErrorCodes.ProcessNotReady);
        File.ReadAllLines(Log).Should().HaveCount(3, "one start plus two restarts");
    }

    [SkippableFact]
    public async Task A_ready_process_that_crashes_is_restarted_and_reported()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX shell processes.");
        // The first run stays up (ready) until the test listens, then dies; later runs stay up.
        var flaky = Sh("flaky", "if [ ! -f \"$ROOT/ran\" ]; then touch \"$ROOT/ran\"; until [ -f \"$ROOT/die\" ]; do sleep 0.1; done; exit 7; fi; while :; do sleep 0.1; done");
        await using var supervisor = await StartAsync(flaky);
        var changes = new ConcurrentQueue<SandboxProcessStatus>();
        supervisor.ProcessChanged += changes.Enqueue;
        File.WriteAllText(Path.Combine(_root, "die"), "");

        await Eventually(() => supervisor.Processes[0] is { Restarts: 1, State: SandboxProcessState.Ready });
        changes.Should().Contain(s => s.State == SandboxProcessState.Restarting && s.LastExitCode == 7);
        supervisor.Processes[0].LastExitCode.Should().Be(7);
    }

    [SkippableFact]
    public async Task Clean_exit_under_on_failure_is_stopped_not_restarted()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX shell processes.");
        var once = Sh("once", "echo run >> \"$LOG\"; until [ -e \"$ROOT/end\" ]; do sleep 0.05; done; exit 0");
        await using var supervisor = await StartAsync(once);
        await File.WriteAllTextAsync(Path.Combine(_root, "end"), "");
        await Eventually(() => supervisor.Processes[0].State == SandboxProcessState.Stopped);
        await Task.Delay(800);
        File.ReadAllLines(Log).Should().ContainSingle();
        supervisor.Processes[0].Restarts.Should().Be(0);
    }

    [SkippableFact]
    public async Task Always_restarts_even_after_a_clean_exit()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX shell processes.");
        var tick = Sh("tick", "echo run >> \"$LOG\"; sleep 0.7; exit 0") with { Restart = SandboxProcessRestart.Always, MaxRestarts = 10 };
        await using var supervisor = await StartAsync(tick);
        await Eventually(() => File.Exists(Log) && File.ReadAllLines(Log).Length >= 3);
        supervisor.Processes[0].Restarts.Should().BeGreaterThanOrEqualTo(2);
    }

    [SkippableFact]
    public async Task A_check_that_could_not_be_made_is_made_again_and_named_when_the_time_is_over()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX shell processes.");
        string check = Path.Combine(_root, "check");
        var waits = Sh("waits", "while :; do sleep 0.1; done") with { ReadinessCommand = [check], ReadinessTimeout = TimeSpan.FromSeconds(1) };
        var late = async () => await StartAsync(waits);
        (await late.Should().ThrowAsync<SandboxRequestException>()).Which.Message.Should().Contain("could not be checked").And.Contain(check);

        var start = StartAsync(waits with { ReadinessTimeout = TimeSpan.FromSeconds(30) });
        await Task.Delay(500);
        start.IsCompleted.Should().BeFalse();
        File.CreateSymbolicLink(check, "/usr/bin/true");
        await using var supervisor = await start;
        supervisor.Processes[0].State.Should().Be(SandboxProcessState.Ready);
        supervisor.Processes[0].Message.Should().BeNull();
    }

    [SkippableFact]
    public async Task A_check_that_can_be_made_again_is_not_named_when_the_time_is_over()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX shell processes.");
        string check = Path.Combine(_root, "check");
        var waits = Sh("waits", "while :; do sleep 0.1; done") with { ReadinessCommand = [check], ReadinessTimeout = TimeSpan.FromSeconds(3) };
        var start = StartAsync(waits);
        await Task.Delay(500);
        File.CreateSymbolicLink(check, "/usr/bin/false");

        var late = async () => await start;
        (await late.Should().ThrowAsync<SandboxRequestException>()).Which.Message.Should().Contain("was not ready").And.NotContain("could not be checked");
    }

    [SkippableFact]
    public async Task Readiness_timeout_fails_with_the_not_ready_code_and_stops_the_process()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX shell processes.");
        var stuck = Sh("stuck", "trap 'echo stopped >> \"$LOG\"; exit 0' TERM; while :; do sleep 0.1; done") with
        {
            ReadinessCommand = ["/usr/bin/false"],
            ReadinessTimeout = TimeSpan.FromSeconds(1),
        };
        var act = async () => await StartAsync(stuck);
        (await act.Should().ThrowAsync<SandboxRequestException>()).Which.Message.Should().Contain("stuck").And.Contain(SandboxErrorCodes.ProcessNotReady);
        await Eventually(() => File.Exists(Log) && File.ReadAllText(Log).Contains("stopped"));
    }
}
