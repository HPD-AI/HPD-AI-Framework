using System.Text;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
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
        }.WithHostDesktop(new HostDesktopOptions(
            Apps: [new HostDesktopApp("fixture", [python, fixture])],
            // The fixture's files, and the helper's: a desktop client reads its own program inside the unit.
            ReadablePaths: [Path.GetDirectoryName(Path.GetFullPath(fixture))!, Path.GetDirectoryName(Path.GetFullPath(helper))!],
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
            };
            foreach (var socket in new[] { "/var/run/docker.sock", "/run/docker.sock", $"/run/user/{uid}/bus", "/run/dbus/system_bus_socket" })
                if (File.Exists(socket) || Directory.Exists(Path.GetDirectoryName(socket)))
                    checks.Add(($"{socket} is not reachable", $"test -S {socket} && echo visible || echo hidden"));
            // Every socket something on the host listens on (the kernel's tables, one per network namespace): none of
            // their paths may exist for the desktop.
            var live = HostSocketPaths();
            checks.Add(($"none of the host's {live.Count} live Unix sockets is reachable",
                "for p in " + string.Join(" ", live.Select(path => "'" + path.Replace("'", "'\\''") + "'")) +
                "; do [ -S \"$p\" ] && echo \"visible $p\"; done; echo hidden"));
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

    /// <summary>The paths of the host's bound Unix sockets outside temp directories, from every network namespace a process here belongs to.</summary>
    private static IReadOnlyList<string> HostSocketPaths()
    {
        var tables = new List<string> { "/proc/net/unix" };
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var process in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(process), out _)) continue;
            try
            {
                if (new FileInfo(Path.Combine(process, "ns", "net")).LinkTarget is { } ns && namespaces.Add(ns))
                    tables.Add(Path.Combine(process, "net", "unix"));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            try
            {
                foreach (var line in File.ReadAllLines(table).Skip(1))
                {
                    var fields = line.Split(' ', 8, StringSplitOptions.RemoveEmptyEntries);
                    // Under /tmp and /var/tmp a path means the unit's own private directory inside the desktop (its display
                    // and buses are bound there); the host's are not mounted, which the /tmp check proves separately.
                    if (fields.Length == 8 && fields[7].StartsWith('/') &&
                        !fields[7].StartsWith("/tmp/", StringComparison.Ordinal) && !fields[7].StartsWith("/var/tmp/", StringComparison.Ordinal))
                        paths.Add(fields[7]);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return paths.Order(StringComparer.Ordinal).ToArray();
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
