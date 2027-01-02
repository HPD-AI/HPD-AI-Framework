using System.Net.Sockets;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess.Sessions;
using Xunit;

namespace HPD.Environment.HostProcess.Tests.Sessions;

/// <summary>
/// The session launcher end to end on a real Unix socket: the server side in-process (as launchd would run it, once
/// per connection), real processes spawned through posix_spawn. macOS and Linux.
/// </summary>
public sealed class SessionLauncherTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hpd-launcher-" + Guid.NewGuid().ToString("N")[..8]);
    private Socket? _listener;
    private Task? _accepting;
    private readonly CancellationTokenSource _stop = new();
    private string SocketPath => Path.Combine(_dir, "launcher.sock");

    public Task InitializeAsync()
    {
        if (OperatingSystem.IsWindows()) return Task.CompletedTask;
        Directory.CreateDirectory(_dir);
        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        _listener.Listen(8);
        _accepting = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                Socket client;
                try { client = await _listener.AcceptAsync(_stop.Token); }
                catch { return; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = new NetworkStream(client, ownsSocket: false))
                        await SessionLauncherServer.RunAsync(stream, new Dictionary<string, string>
                        {
                            ["PATH"] = "/usr/bin:/bin",
                            ["HOME"] = _dir,
                            ["BAR"] = "from-the-session",
                        });
                });
            }
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener?.Dispose();
        if (_accepting is not null) await _accepting;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private Task<SessionLauncherConnection> Start(string[] argv, bool stdin = false, bool merge = false,
        IReadOnlyList<KeyValuePair<string, string?>>? env = null, string? cwd = null) =>
        SessionLauncherConnection.StartAsync(SocketPath, new SessionStart(argv, env ?? [], cwd, stdin, merge), CancellationToken.None);

    private static async Task<(string Out, string Err, SessionEvent.Exited? Exit)> Drain(SessionLauncherConnection c)
    {
        var o = new StringBuilder();
        var e = new StringBuilder();
        SessionEvent.Exited? exit = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var ev in c.ReadEventsAsync(timeout.Token))
            switch (ev)
            {
                case SessionEvent.Output { StandardError: false } x: o.Append(Encoding.UTF8.GetString(x.Bytes)); break;
                case SessionEvent.Output x: e.Append(Encoding.UTF8.GetString(x.Bytes)); break;
                case SessionEvent.Exited x: exit = x; break;
            }
        return (o.ToString(), e.ToString(), exit);
    }

    [Fact]
    public async Task Relays_stdout_stderr_and_the_exit_code_separately()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var c = await Start(["/bin/sh", "-c", "echo out; echo err >&2; exit 3"]);
        Assert.True(c.Pid > 0);
        var (o, e, exit) = await Drain(c);
        Assert.Equal("out\n", o);
        Assert.Equal("err\n", e);
        Assert.Equal(new SessionEvent.Exited(3, null), exit);
    }

    [Fact]
    public async Task Merges_stderr_into_stdout_when_asked()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var c = await Start(["/bin/sh", "-c", "echo out; echo err >&2"], merge: true);
        var (o, e, exit) = await Drain(c);
        Assert.Equal("out\nerr\n", o);
        Assert.Equal("", e);
        Assert.Equal(0, exit?.Code);
    }

    [Fact]
    public async Task Passes_standard_input_on_and_closes_it()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var c = await Start(["/bin/cat"], stdin: true);
        await c.WriteStdinAsync("hello "u8.ToArray(), CancellationToken.None);
        await c.WriteStdinAsync("session"u8.ToArray(), CancellationToken.None);
        await c.CloseStdinAsync(CancellationToken.None);
        var (o, _, exit) = await Drain(c);
        Assert.Equal("hello session", o);
        Assert.Equal(0, exit?.Code);
    }

    [Fact]
    public async Task A_signal_reaches_a_program_that_does_not_read_its_input()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var c = await Start(["/bin/sleep", "60"], stdin: true);
        await c.WriteStdinAsync(new byte[1_000_000], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await c.SignalAsync(15, CancellationToken.None);

        var (_, _, exit) = await Drain(c);

        Assert.Equal(15, exit?.Signal);
    }

    [Fact]
    public async Task Without_standard_input_the_child_reads_end_of_file()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var c = await Start(["/bin/cat"]);
        var (o, _, exit) = await Drain(c);
        Assert.Equal("", o);
        Assert.Equal(0, exit?.Code);
    }

    [Fact]
    public async Task Starts_from_the_session_environment_and_applies_the_overrides()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var c = await Start(["/bin/sh", "-c", "echo \"$HOME|$FOO|${BAR:-unset}\""],
            env: [new("FOO", "set by the provider"), new("BAR", null)]);
        var (o, _, _) = await Drain(c);
        Assert.Equal($"{_dir}|set by the provider|unset\n", o);
    }

    [Fact]
    public async Task Runs_in_the_working_directory()
    {
        if (OperatingSystem.IsWindows()) return;
        await File.WriteAllTextAsync(Path.Combine(_dir, "here.txt"), _dir);
        await using var c = await Start(["/bin/sh", "-c", "cat here.txt"], cwd: _dir);
        var (o, _, _) = await Drain(c);
        Assert.Equal(_dir, o);
    }

    [Fact]
    public async Task A_signal_reaches_the_process_group()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var c = await Start(["/bin/sh", "-c", "sleep 30 & wait"]);
        await Task.Delay(300);
        await c.SignalAsync(15, CancellationToken.None);
        var (_, _, exit) = await Drain(c);
        Assert.Equal(15, exit?.Signal);
    }

    [Fact]
    public async Task Ending_the_connection_kills_the_process()
    {
        if (OperatingSystem.IsWindows()) return;
        var c = await Start(["/bin/sleep", "30"]);
        var pid = c.Pid;
        Assert.True(Alive(pid));
        await c.DisposeAsync();
        for (var until = DateTime.UtcNow.AddSeconds(10); Alive(pid) && DateTime.UtcNow < until;) await Task.Delay(100);
        Assert.False(Alive(pid), $"pid {pid} outlived its connection");
    }

    [Fact]
    public async Task A_program_that_cannot_start_is_reported_by_the_launcher()
    {
        if (OperatingSystem.IsWindows()) return;
        var e = await Assert.ThrowsAsync<IOException>(() => Start(["/no/such/program"]));
        Assert.Contains("could not start /no/such/program", e.Message);
    }

    [Fact]
    public void The_peer_of_a_local_connection_is_this_user()
    {
        if (OperatingSystem.IsWindows()) return;
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        client.Connect(new UnixDomainSocketEndPoint(SocketPath));
        Assert.Equal(GetUid(), Libc.Instance.PeerUid((int)client.SafeHandle.DangerousGetHandle()));
    }

    [Fact]
    public void The_launch_agent_listens_in_the_account_home_and_names_who_may_connect()
    {
        var plist = SessionLauncher.LaunchAgentPlist("/opt/hpd/hpd-session-launcher", "/Users/agent", [501], "/Users/agent/.hpd-session/launcher.log");
        Assert.Contains("<string>/Users/agent/.hpd-session/launcher.sock</string>", plist);
        Assert.Contains("<string>--allow-uid</string><string>501</string>", plist);
        Assert.Contains("<key>inetdCompatibility</key>", plist);
        Assert.Contains("<string>Aqua</string>", plist);
    }

    private static ProcessInvocationSpec Spec(string script) => new()
    {
        Target = new TargetHandle<ExecutionUnit>(
            new TargetRoute { Kind = new TargetKind("test.unit"), Scope = new ResourceScope("test"), ProviderId = HostProcessProviderDescriptor.ProviderId },
            TargetHandleLifetime.LiveCapability, TargetHandleAuthority.Control, ProviderGeneration: 0),
        Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script] },
    };

    [Fact]
    public async Task A_session_invocation_reports_output_and_exit_like_any_process()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var handle = new HostProcessSessionInvocationHandle(Spec("echo hi; echo oops >&2; exit 4"), null, SocketPath);
        await handle.StartAsync(CancellationToken.None);
        var chunks = new List<string>();
        await foreach (var c in handle.ReadOutputAsync()) chunks.Add($"{c.Stream}:{Encoding.UTF8.GetString(c.Bytes.Span)}");
        var result = await handle.WaitAsync();
        Assert.Equal(ProcessCompletionKind.Exited, result.CompletionKind);
        Assert.Equal(4, result.ExitCode);
        Assert.True(result.SystemProcessId > 0);
        Assert.Equal("hi\n", Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span));
        Assert.Equal("oops\n", Encoding.UTF8.GetString(result.Output.Stderr.CapturedBytes.Span));
        Assert.Contains("Stdout:hi\n", chunks);
    }

    [Fact]
    public async Task A_session_invocation_stops_gracefully()
    {
        if (OperatingSystem.IsWindows()) return;
        // The signal reaches the sleep as well as the shell. When the sleep ends first, a single wait returns, and the shell would end by itself.
        await using var handle = new HostProcessSessionInvocationHandle(Spec("sleep 30 & while :; do wait; done"), null, SocketPath);
        await handle.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        await handle.StopAsync(new ProcessStopRequest(StopKind.GracefulThenKill, GracePeriod: TimeSpan.FromSeconds(5)));
        var result = await handle.WaitAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ProcessCompletionKind.Stopped, result.CompletionKind);
    }

    [Fact]
    public async Task Without_a_launcher_the_invocation_fails_to_start_and_says_why()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var handle = new HostProcessSessionInvocationHandle(Spec("true"), null, Path.Combine(_dir, "nobody.sock"));
        var e = await Assert.ThrowsAsync<IOException>(() => handle.StartAsync(CancellationToken.None).AsTask());
        Assert.Contains("no session launcher answers", e.Message);
        Assert.Equal(ProcessCompletionKind.FailedToStart, (await handle.WaitAsync()).CompletionKind);
    }

    [Fact]
    public void An_account_home_is_found_by_name()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal("/", Libc.Instance.HomeOf("root") is "/var/root" or "/root" ? "/" : Libc.Instance.HomeOf("root"));
        Assert.Null(Libc.Instance.HomeOf("no-such-account-hpd"));
    }

    [Fact]
    public async Task A_program_runs_in_the_session_and_its_output_comes_back()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await SessionAccounts.RunAtAsync(SocketPath, ["/bin/sh", "-c", "echo session; echo note >&2; exit 5"], TimeSpan.FromSeconds(20), CancellationToken.None);
        Assert.Equal(new SessionRunResult(5, null, "session\n", "note\n"), r);
    }

    [Fact]
    public async Task Readiness_off_macOS_says_so()
    {
        if (OperatingSystem.IsMacOS()) return;
        var readiness = await SessionAccounts.CheckAsync("hpdagent");
        Assert.False(readiness.Ready);
        Assert.Equal("platform", readiness.FirstProblem?.Name);
    }

    private static bool Alive(int pid) => kill(pid, 0) == 0;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill")]
    private static extern int kill(int pid, int signal);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();
}
