using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// The session launcher: runs processes in an account's GUI session for the Host Process provider
/// (<see cref="ProcessInteractivePolicy.SessionAccount"/>). It is the account's LaunchAgent in launchd's inetd mode
/// on a Unix socket in the account's home: launchd starts it, at login and in the account's own GUI session, once
/// per connection, with the connection as its standard input. Only the user ids it is given may connect.
/// </summary>
public static class SessionLauncher
{
    /// <summary>The LaunchAgent's label.</summary>
    public const string Label = "dev.hpd.session-launcher";

    /// <summary>Where an account's launcher listens: a directory of its home that it owns.</summary>
    public static string SocketPath(string accountHome) => $"{accountHome}/.hpd-session/launcher.sock";

    /// <summary>
    /// The LaunchAgent that installs the launcher for an account (write it to
    /// <c>~account/Library/LaunchAgents/dev.hpd.session-launcher.plist</c>, as the account, before it logs in; make
    /// <c>~account/.hpd-session</c>, owned by the account). <paramref name="allowedUids"/> are the users whose
    /// processes may start processes in the session: the owner of the agent, never the account itself.
    /// </summary>
    public static string LaunchAgentPlist(string launcherPath, string accountHome, IEnumerable<int> allowedUids, string? logPath = null)
    {
        var arguments = new List<string> { launcherPath };
        foreach (var uid in allowedUids) { arguments.Add("--allow-uid"); arguments.Add(uid.ToString(CultureInfo.InvariantCulture)); }
        if (logPath is not null) { arguments.Add("--log"); arguments.Add(logPath); }
        static string X(string s) => SecurityElement.Escape(s);
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
              <key>Label</key><string>{Label}</string>
              <key>LimitLoadToSessionType</key><string>Aqua</string>
              <key>ProgramArguments</key><array>{string.Concat(arguments.Select(a => $"<string>{X(a)}</string>"))}</array>
              <key>Sockets</key><dict><key>Listener</key><dict>
                <key>SockPathName</key><string>{X(SocketPath(accountHome))}</string>
                <key>SockPathMode</key><integer>438</integer>
              </dict></dict>
              <key>inetdCompatibility</key><dict><key>Wait</key><false/></dict>
            </dict></plist>

            """;
    }

    /// <summary>
    /// The launcher's main: <c>setup</c>, <c>check</c> and <c>remove</c> for the user (<see cref="SessionLauncherCli"/>); <c>sandbox</c>, which prepares Windows for developer tools (<see cref="WindowsSandboxCli"/>);
    /// on Windows <c>serve</c>, as the account's logon task runs it (<see cref="WindowsSessionLauncher"/>); otherwise, as launchd runs it, <c>--allow-uid &lt;uid&gt;</c> (repeatable) and <c>--log &lt;file&gt;</c>. Standard input
    /// is the connection (launchd's inetd mode); standard output and error, which launchd may also point at it, are
    /// moved to the log before anything can write to them.
    /// </summary>
    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["sandbox", ..]) return await WindowsSandboxCli.RunAsync(args[1..], Console.Out).ConfigureAwait(false);
        if (SessionLauncherCli.Handles(args)) return await SessionLauncherCli.RunAsync(args).ConfigureAwait(false);
        if (OperatingSystem.IsWindows()) return await WindowsSessionLauncher.ServeAsync(args).ConfigureAwait(false);
        var allowed = new HashSet<uint>();
        string? log = null;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--allow-uid" when i + 1 < args.Length && uint.TryParse(args[++i], CultureInfo.InvariantCulture, out var uid): allowed.Add(uid); break;
                case "--log" when i + 1 < args.Length: log = args[++i]; break;
                default: return 2;
            }
        RedirectStandardStreams(log ?? "/dev/null");
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) { Console.Error.WriteLine("hpd-session-launcher: macOS or Linux only"); return 2; }

        var peer = Libc.Instance.PeerUid(0);
        if (peer is not { } who || !allowed.Contains(who))
        {
            Console.Error.WriteLine($"hpd-session-launcher: refused a connection from uid {peer?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}");
            return 1;
        }
        using var socket = new Socket(new SafeSocketHandle(0, ownsHandle: false));
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        try
        {
            await SessionLauncherServer.RunAsync(stream).ConfigureAwait(false);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"hpd-session-launcher: {e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    private static unsafe void RedirectStandardStreams(string path)
    {
        var p = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            // O_WRONLY | O_CREAT | O_APPEND, 0600
            var flags = 0x1 | (OperatingSystem.IsMacOS() ? 0x200 | 0x8 : 0x40 | 0x400);
            var fd = Libc.Instance.Open((byte*)p, flags, 0x180);
            if (fd < 0) return;
            Libc.Instance.Dup2(fd, 1);
            Libc.Instance.Dup2(fd, 2);
            if (fd > 2) Libc.Instance.Close(fd);
        }
        finally { Marshal.FreeCoTaskMem(p); }
    }
}
