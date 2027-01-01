using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A desktop on this machine, under its OS sandbox: no container engine, nothing on the host's display. The GTK fixture starts with it, and the
/// helper runs on it, as in a container.
/// </summary>
internal static class HostDesktop
{
    public static Task<LiveDesktop> StartAsync(string fixture, string python, bool windowManager) => LiveDesktop.OpenAsync(new LocalEnvironment
    {
        Desktops =
        {
            [LiveDesktop.Name] = new()
            {
                Apps = [new(OpenCheck.App, LiveDesktop.WithPid(python, Path.GetFullPath(fixture))) { StartWithDesktop = true }],
                // The fixture's files only: the helper's own directory is readable by the helper alone (HelperLocator).
                ReadablePaths = [Path.GetDirectoryName(Path.GetFullPath(fixture))!],
                WindowManager = windowManager,
            },
        },
    });

    /// <summary>
    /// What the desktop's processes must not see: a file in the host's /tmp, the host's container engine and session bus
    /// sockets, the host's home. Each line is "ok" or "FAIL" with what was found.
    /// </summary>
    public static async Task<IReadOnlyList<(bool Ok, string What)>> CheckIsolationAsync(LiveDesktop desktop)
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
            var uid = (await desktop.ShAsync("id -u")).Output;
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
                var seen = (await desktop.ShAsync(script)).Output;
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
}
