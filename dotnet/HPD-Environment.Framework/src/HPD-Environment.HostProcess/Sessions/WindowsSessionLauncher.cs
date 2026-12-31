using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// The Windows session launcher: <c>hpd-session-launcher serve --account &lt;name&gt; --allow-sid &lt;sid&gt;... [--log &lt;file&gt;]</c>,
/// started at the agent account's logon by its scheduled task, in its session and as it. It gives up its console (a
/// console window would be a window of the agent's desktop) and serves the account's pipe (<see cref="WindowsSessionPipe"/>)
/// until the session ends, one connection per process (<see cref="SessionLauncherServer"/>).
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsSessionLauncher
{
    public static async Task<int> ServeAsync(string[] args)
    {
        if (args is not ["serve", ..]) return 2;
        string? account = null, log = null;
        var allowed = new HashSet<SecurityIdentifier>();
        for (var i = 1; i < args.Length; i++)
            switch (args[i])
            {
                case "--account" when i + 1 < args.Length: account = args[++i]; break;
                case "--allow-sid" when i + 1 < args.Length: allowed.Add(new SecurityIdentifier(args[++i])); break;
                case "--log" when i + 1 < args.Length: log = args[++i]; break;
                default: return 2;
            }
        if (account is null || allowed.Count == 0) return 2;
        if (!string.Equals(System.Environment.UserName, account, StringComparison.OrdinalIgnoreCase)) return 2;
        FreeConsole();

        log ??= Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "HPD", "session-launcher.log");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var gate = new object();
        void Log(string line)
        {
            lock (gate)
                try { File.AppendAllText(log, $"{DateTime.UtcNow:O} {line}{System.Environment.NewLine}"); }
                catch (IOException) { }
        }
        Log($"serving {WindowsSessionPipe.Name(account)} in session {Process.GetCurrentProcess().SessionId} for {string.Join(", ", allowed)}");
        try
        {
            await WindowsSessionPipe.ServeAsync(account, allowed, (stream, admit, ct) => SessionLauncherServer.RunAsync(stream, ct: ct, admit: admit), Log, CancellationToken.None).ConfigureAwait(false);
            return 0;
        }
        catch (Exception e)
        {
            Log($"{e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();
}
