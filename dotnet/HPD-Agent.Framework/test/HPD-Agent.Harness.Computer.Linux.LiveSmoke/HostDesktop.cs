using System.Text;
using HPD.Agent.Sandbox;
using HPD.Agent.ToolHarness.Computer.Sandbox;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A desktop on this machine, in a Host Process unit under its OS sandbox: no container engine, nothing on the host's
/// display. The desktop and the GTK fixture are the unit's one service (<see cref="SandboxDesktop.WithHostDesktop"/>);
/// the helper is a sidecar, as in a container.
/// </summary>
internal sealed class HostDesktop : IAsyncDisposable
{
    private readonly EnvironmentSandboxMiddleware _middleware;

    private HostDesktop(EnvironmentSandboxMiddleware middleware, ISandboxSession session, int fixturePid)
    {
        _middleware = middleware;
        Session = session;
        FixtureProcessId = fixturePid;
    }

    public ISandboxSession Session { get; }

    /// <summary>The fixture's process id in the desktop's PID namespace, the one AT-SPI and its windows report.</summary>
    public int FixtureProcessId { get; }

    public static async Task<HostDesktop> StartAsync(string helper, string fixture, string python, bool windowManager)
    {
        var request = new SandboxSessionRequest
        {
            Isolation = ProcessIsolationPolicy.Default with
            {
                Mode = ProcessIsolationMode.Isolated,
                Violations = ProcessViolationPolicy.Default with { Action = ProcessViolationAction.ObserveOnly },
            },
        }.WithHostDesktop(new LinuxHostDesktopOptions(
            HelperPath: helper,
            Apps: [("fixture", $"{python} {fixture}")],
            ReadablePaths: [Path.GetDirectoryName(Path.GetFullPath(fixture))!],
            WindowManager: windowManager));
        var middleware = new EnvironmentSandboxMiddleware(new HostProcessProviderModule(), request,
            serviceDiagnostics: line => Console.Error.WriteLine($"  | {line}"));
        try
        {
            await middleware.InitializeAsync();
            var session = middleware.Session!;
            foreach (var service in session.Services!.Services)
                Console.Error.WriteLine($"  (service {service.Name}: {service.State})");
            return new HostDesktop(middleware, session, await ReadPidAsync(session));
        }
        catch
        {
            await middleware.DisposeAsync();
            throw;
        }
    }

    private static async Task<int> ReadPidAsync(ISandboxSession session)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var result = await session.Execution.EnvironmentRuntime!.RunProcessAsync(new ProcessInvocationSpec
            {
                Target = session.Execution.ExecutionTarget,
                Command = new ProcessCommandSpec { FileName = "/bin/cat", Arguments = [SandboxDesktop.HostAppPidFile("fixture")] },
                Isolation = session.Execution.Isolation,
            });
            if (result.ExitCode == 0 && int.TryParse(Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim(), out int pid))
                return pid;
            if (DateTime.UtcNow > until) throw new InvalidOperationException("the fixture never wrote its process id");
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// What the desktop's processes must not see: a file in the host's /tmp, the host's container engine and session bus
    /// sockets, the host's home. Each line is "ok" or "FAIL" with what was found.
    /// </summary>
    public async Task<IReadOnlyList<(bool Ok, string What)>> CheckIsolationAsync()
    {
        var probe = Path.Combine("/tmp", "hpd-host-probe-" + Guid.NewGuid().ToString("N"));
        // A file the user keeps in their home. The home may still show the folders leading to the helper or an app
        // that the unit is allowed to read: those are the sandbox's own mount points, not the user's files.
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        var homeProbe = Path.Combine(home, ".hpd-home-probe-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(probe, "host");
        await File.WriteAllTextAsync(homeProbe, "host");
        try
        {
            var uid = await ShAsync("id -u");
            var checks = new List<(string What, string Script)>
            {
                ("the host's /tmp is not visible", $"test -e {probe} && echo visible || echo hidden"),
                ("a file in the host's home is not visible", $"test -e {homeProbe} && echo visible || echo hidden"),
                ("/run does not exist and /var holds only the unit's private /var/tmp",
                    "[ ! -e /run ] && [ \"$(ls -A /var 2>/dev/null)\" = tmp ] && echo hidden || echo \"visible run:$(ls -A /run 2>/dev/null) var:$(ls -A /var 2>/dev/null)\""),
                // The whole view, except the unit's own /tmp and the kernel's /proc, /dev and /sys: no socket at all.
                ("no Unix socket is reachable outside the unit's /tmp",
                    "s=$(find / \\( -path /proc -o -path /tmp -o -path /dev -o -path /sys \\) -prune -o -type s -print 2>/dev/null | head -1); [ -n \"$s\" ] && echo \"visible $s\" || echo hidden"),
            };
            foreach (var socket in new[] { "/var/run/docker.sock", "/run/docker.sock", $"/run/user/{uid}/bus", "/run/dbus/system_bus_socket" })
                if (File.Exists(socket) || Directory.Exists(Path.GetDirectoryName(socket)))
                    checks.Add(($"{socket} is not reachable", $"test -S {socket} && echo visible || echo hidden"));
            var results = new List<(bool, string)>();
            foreach (var (what, script) in checks)
            {
                var seen = await ShAsync(script);
                results.Add((seen == "hidden", $"{what} [{seen}]"));
            }
            return results;
        }
        finally
        {
            File.Delete(probe);
            File.Delete(homeProbe);
        }
    }

    private async Task<string> ShAsync(string script)
    {
        var result = await Session.Execution.EnvironmentRuntime!.RunProcessAsync(new ProcessInvocationSpec
        {
            Target = Session.Execution.ExecutionTarget,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script] },
            Isolation = Session.Execution.Isolation,
        });
        return Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim();
    }

    public ValueTask DisposeAsync() => _middleware.DisposeAsync();
}
