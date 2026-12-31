using System.Security.Principal;
using System.Text;
using HPD.Environment.HostProcess.Sessions;
using Xunit;

namespace HPD.Environment.HostProcess.Tests.Sessions;

/// <summary>
/// The Windows session launcher end to end on a real named pipe, in this session and as this user (who stands in for
/// both the agent and its owner): the server loop in-process, as the logon task would run it, real processes in a
/// job on WinSta0\Default. Windows only; on other systems each test returns at once.
/// </summary>
public sealed class WindowsSessionLauncherTests : IAsyncLifetime
{
    private readonly CancellationTokenSource _stop = new();
    private readonly string _account = System.Environment.UserName;
    private Task? _serving;
    private readonly List<string> _log = [];

    public Task InitializeAsync()
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        var me = WindowsIdentity.GetCurrent().User!;
        _serving = Task.Run(() => WindowsSessionPipe.ServeAsync(_account, [me], (stream, admit, ct) => SessionLauncherServer.RunAsync(stream, ct: ct, admit: admit),
            line => { lock (_log) _log.Add(line); }, _stop.Token));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_serving is not null) await _serving;
    }

    private static int ThisSession => System.Diagnostics.Process.GetCurrentProcess().SessionId;

    private async Task<SessionLauncherConnection> Start(string[] argv, bool stdin = false, bool merge = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        // The server may still be making its first instance.
        for (var attempt = 0; ; attempt++)
            try
            {
                return await SessionLauncherConnection.StartOnPipeAsync(_account, WindowsIdentity.GetCurrent().User!, ThisSession,
                    new SessionStart(argv, [new("HPD_TEST", "from-the-client")], null, stdin, merge), CancellationToken.None);
            }
            catch (IOException) when (attempt < 20) { await Task.Delay(100); }
    }

    private static async Task<(string Out, string Err, SessionEvent.Exited? Exit)> Drain(SessionLauncherConnection c)
    {
        var o = new StringBuilder();
        var e = new StringBuilder();
        SessionEvent.Exited? exit = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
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
    public async Task Relays_output_the_exit_code_and_the_environment()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var c = await Start(["cmd.exe", "/d", "/c", "echo out %HPD_TEST% & echo err 1>&2 & exit 3"]);
        var (o, e, exit) = await Drain(c);
        Assert.Contains("out from-the-client", o);
        Assert.Contains("err", e);
        Assert.Equal(3, exit?.Code);
        Assert.Null(exit?.Signal);
    }

    [Fact]
    public async Task Merges_standard_error_into_standard_output()
    {
        // One pipe for both streams: the inherit list must name it once (twice is ERROR_INVALID_PARAMETER, CI).
        if (!OperatingSystem.IsWindows()) return;
        await using var c = await Start(["cmd.exe", "/d", "/c", "echo out & echo err 1>&2"], merge: true);
        var (o, e, exit) = await Drain(c);
        Assert.Contains("out", o);
        Assert.Contains("err", o);
        Assert.Equal("", e);
        Assert.Equal(0, exit?.Code);
    }

    [Fact]
    public async Task Passes_standard_input_on_until_its_end()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var c = await Start(["findstr.exe", "^"], stdin: true);
        await c.WriteStdinAsync(Encoding.UTF8.GetBytes("hello session\r\n"), CancellationToken.None);
        await c.CloseStdinAsync(CancellationToken.None);
        var (o, _, exit) = await Drain(c);
        Assert.Contains("hello session", o);
        Assert.Equal(0, exit?.Code);
    }

    [Fact]
    public async Task A_kill_ends_the_process_tree_and_reports_the_signal()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var c = await Start(["ping.exe", "-n", "60", "127.0.0.1"]);
        await c.SignalAsync(9, CancellationToken.None);
        var (_, _, exit) = await Drain(c);
        Assert.Equal(9, exit?.Signal);
    }

    [Fact]
    public async Task Clients_that_leave_at_once_do_not_end_the_launcher()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using (await Start(["cmd.exe", "/d", "/c", "exit 0"])) { } // the server is up
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 100; i++)
            {
                await using var client = new System.IO.Pipes.NamedPipeClientStream(".", WindowsSessionPipe.Name(_account),
                    System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                await client.ConnectAsync(30_000);
            }
        })));
        Assert.False(_serving!.IsCompleted, _serving.Exception?.ToString());
        await using var c = await Start(["cmd.exe", "/d", "/c", "echo still here"]);
        Assert.Contains("still here", (await Drain(c)).Out);
    }

    [Fact]
    public async Task A_launcher_that_stops_ends_its_connections_and_another_can_start_at_once()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using (await Start(["ping.exe", "-n", "60", "127.0.0.1"]))
        {
            await _stop.CancelAsync();
            await _serving!.WaitAsync(TimeSpan.FromSeconds(30));
        }

        using var stop = new CancellationTokenSource();
        var next = WindowsSessionPipe.ServeAsync(_account, [], (_, _, _) => Task.CompletedTask, _ => { }, stop.Token);
        Assert.False(next.IsCompleted, next.Exception?.ToString());
        await stop.CancelAsync();
        await next;
    }

    [Fact]
    public async Task The_client_refuses_a_pipe_another_user_owns_or_another_session_serves()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using (await Start(["cmd.exe", "/d", "/c", "exit 0"])) { } // the server is up
        var someoneElse = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var owner = await Assert.ThrowsAsync<IOException>(() =>
            WindowsSessionPipe.ConnectAsync(_account, someoneElse, null, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Contains("is owned by", owner.Message);
        var session = await Assert.ThrowsAsync<IOException>(() =>
            WindowsSessionPipe.ConnectAsync(_account, WindowsIdentity.GetCurrent().User!, ThisSession + 1000, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Contains("is served from session", session.Message);
    }

    [Fact]
    public void The_pipe_lets_in_the_owner_and_the_agent_and_denies_the_network()
    {
        if (!OperatingSystem.IsWindows()) return;
        var agent = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var owner = new SecurityIdentifier("S-1-5-21-1-2-3-1002");
        var rules = WindowsSessionPipe.Security(agent, [owner]).GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<System.IO.Pipes.PipeAccessRule>().ToList();
        Assert.Contains(rules, r => r.IdentityReference == owner && r.AccessControlType == System.Security.AccessControl.AccessControlType.Allow);
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-2" && r.AccessControlType == System.Security.AccessControl.AccessControlType.Deny);
        Assert.DoesNotContain(rules, r => r.IdentityReference.Value is "S-1-1-0" or "S-1-5-11" or "S-1-5-32-545"); // Everyone, Authenticated Users, Users
    }
}
