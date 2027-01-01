using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// <c>hpd-session-launcher setup | check | remove</c> on Windows Server, run by the user who owns the agent:
/// <list type="bullet">
/// <item><c>setup --account &lt;name&gt; [--grant &lt;program&gt;]... [--password &lt;pw&gt;] [--port &lt;n&gt;] [--yes] [--print] [--no-check]</c>:
/// shows the administrator script (<see cref="WindowsSessionAccountSetup.AdminScript"/>), runs it elevated once
/// confirmed, stores the account's password in this user's Credential Manager (the RDP client logs in with it), then
/// connects a session and runs the checks. Nothing needs a person afterwards: every unit connects its own session.</item>
/// <item><c>check --account &lt;name&gt; [--no-connect]</c>: the readiness checks; exit 0 when ready.</item>
/// <item><c>remove --account &lt;name&gt; [--delete-account] [--remove-listener] [--yes] [--print]</c>: undoes setup.</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsSessionLauncherCli
{
    public static async Task<int> RunAsync(string[] args, TextWriter o)
    {
        string? account = null, password = null;
        var grants = new List<string>();
        bool yes = false, print = false, check = true, connect = true, deleteAccount = false, removeListener = false;
        var port = WindowsAgentListener.DefaultPort;
        for (var i = 1; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--account": account = Next(); break;
                case "--grant": grants.Add(Path.GetFullPath(Next())); break;
                case "--password": password = Next(); break;
                case "--port": port = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--yes": yes = true; break;
                case "--print": print = true; break;
                case "--no-check": check = false; break;
                case "--no-connect": connect = false; break;
                case "--delete-account": deleteAccount = true; break;
                case "--remove-listener": removeListener = true; break;
                default: o.WriteLine($"hpd-session-launcher: unknown argument {args[i]}"); return 2;
            }
        }
        if (account is null) { o.WriteLine("hpd-session-launcher: --account is required"); return 2; }
        try
        {
            switch (args[0])
            {
                case "check":
                    var readiness = await WindowsSessionAccounts.CheckAsync(account, connect: connect, log: o.WriteLine).ConfigureAwait(false);
                    o.WriteLine(readiness);
                    return readiness.Ready ? 0 : 1;
                case "remove":
                    var removed = await RunAdminAsync(WindowsSessionAccountSetup.RemoveScript(account, deleteAccount, removeListener), null, yes, print, o).ConfigureAwait(false);
                    if (removed == 0 && !print) WindowsSessions.DeletePassword(account);
                    return removed;
                default:
                    return await SetupAsync(account, grants, password, port, yes, print, check, o).ConfigureAwait(false);
            }
        }
        catch (ArgumentException e)
        {
            o.WriteLine($"hpd-session-launcher: {e.Message}");
            return 2;
        }
    }

    private static async Task<int> SetupAsync(string account, List<string> grants, string? password, int port, bool yes, bool print,
        bool check, TextWriter o)
    {
        var owner = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("this user has no SID");
        var exists = WindowsSessions.Sid(account) is not null;
        if (!exists && password is null) password = WindowsSessionAccountSetup.NewPassword();
        if (exists && password is null && WindowsSessions.ReadPassword(account) is null)
        {
            o.WriteLine($"hpd-session-launcher: {account} exists and this user holds no password for it: give it with --password (setup sets it)");
            return 2;
        }
        var launcher = System.Environment.ProcessPath ?? throw new InvalidOperationException("cannot tell where this launcher is");
        var options = new WindowsSessionAccountSetupOptions(account, owner.Value, launcher, grants, password, port);
        o.WriteLine(exists ? $"Setting up the existing account {account} as an agent account." : $"Creating the agent account {account} (a standard user).");
        var code = await RunAdminAsync(WindowsSessionAccountSetup.AdminScript(options), password, yes, print, o).ConfigureAwait(false);
        if (code != 0 || print) return code;
        if (password is not null) WindowsSessions.StorePassword(account, password);
        o.WriteLine($"This user's Credential Manager holds {account}'s password ({WindowsAgentListener.CredentialTarget(account)}).");
        if (!check) return 0;

        o.WriteLine($"Connecting a session of {account} to check it (a first logon builds its profile: a minute or two)...");
        var readiness = await WindowsSessionAccounts.CheckAsync(account, log: o.WriteLine).ConfigureAwait(false);
        o.WriteLine();
        o.WriteLine(readiness);
        o.WriteLine(readiness.Ready ? $"{account} is ready." : $"{account} is not ready.");
        return readiness.Ready ? 0 : 1;
    }

    /// <summary>Shows the script (the password masked), then runs it with Windows PowerShell, elevated (UAC asks when this process is not).</summary>
    internal static async Task<int> RunAdminAsync(string script, string? password, bool yes, bool print, TextWriter o)
    {
        var shown = password is null ? script : script.Replace(WindowsSessionAccountSetup.Q(password), "'********'", StringComparison.Ordinal);
        if (print || !yes)
        {
            o.WriteLine("This runs as an administrator:");
            o.WriteLine("----------------------------------------------------------------");
            o.Write(shown);
            o.WriteLine("----------------------------------------------------------------");
        }
        if (print) return 0;
        if (!yes)
        {
            o.Write("Run it? [y/N] ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes")) { o.WriteLine("Nothing was changed."); return 1; }
        }
        // In this user's own temp directory (closed to other users), deleted once it has run.
        var file = Path.Combine(Path.GetTempPath(), $"hpd-setup-{Guid.NewGuid():N}.ps1");
        // With its mark, without which Windows PowerShell reads names in the machine's old code page.
        await File.WriteAllTextAsync(file, script, System.Text.Encoding.UTF8).ConfigureAwait(false);
        try
        {
            var elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
            // Arguments, not ArgumentList: the elevation prompt needs ShellExecute, which takes one command line.
            var start = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{file}\"")
            {
                UseShellExecute = !elevated,
                Verb = elevated ? "" : "runas",
            };
            using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start Windows PowerShell");
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0) o.WriteLine($"The script failed (exit {process.ExitCode}); running setup again is safe.");
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            o.WriteLine($"The script did not run: {e.Message}");
            return 1;
        }
        finally { File.Delete(file); }
    }
}
