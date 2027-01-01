using HPD.Environment.HostProcess.Sessions;

namespace HPD.Environment.HostProcess;

/// <summary>
/// <c>hpd-session-launcher sandbox setup | check | remove</c>: the step on Windows that needs an administrator once
/// (<see cref="WindowsSandboxSetup"/>).
/// <list type="bullet">
/// <item><c>setup [--tools &lt;folder&gt;]... [--yes] [--print]</c>: shows the script and runs it once confirmed.</item>
/// <item><c>check</c>: what is missing; exit 0 when nothing is.</item>
/// <item><c>remove [--yes] [--print]</c>: takes all of it back.</item>
/// </list>
/// </summary>
internal static class WindowsSandboxCli
{
    public static async Task<int> RunAsync(string[] args, TextWriter o)
    {
        var tools = new List<string>();
        bool yes = false, print = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tools" when i + 1 < args.Length && args[0] == "setup": tools.Add(args[++i]); break;
                case "--yes": yes = true; break;
                case "--print": print = true; break;
                default: o.WriteLine($"hpd-session-launcher sandbox: unknown argument {args[i]}"); return 2;
            }
        }

        string script;
        try
        {
            switch (args.FirstOrDefault())
            {
                case "setup": script = WindowsSandboxSetup.Script(tools); break;
                case "remove": script = WindowsSandboxSetup.RemoveScript(); break;
                case "check" when OperatingSystem.IsWindows(): return Check(o);
                case "check": o.WriteLine("Only Windows needs this."); return 0;
                default: o.WriteLine("hpd-session-launcher sandbox: setup, check or remove"); return 2;
            }
        }
        catch (ArgumentException error)
        {
            o.WriteLine($"hpd-session-launcher: {error.Message}");
            return 2;
        }

        if (!OperatingSystem.IsWindows())
        {
            if (!print)
            {
                o.WriteLine("Only Windows needs this.");
                return 2;
            }

            o.Write(script);
            return 0;
        }

        int code = await WindowsSessionLauncherCli.RunAdminAsync(script, null, yes, print, o).ConfigureAwait(false);
        return code == 0 && !print && args[0] == "setup" ? Check(o) : code;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static int Check(TextWriter o)
    {
        var missing = WindowsSandboxSetup.Missing();
        foreach (string what in missing)
            o.WriteLine($"Sandboxes cannot use {what}.");
        if (missing.Count == 0)
            o.WriteLine("Sandboxes can use developer tools.");
        return missing.Count == 0 ? 0 : 1;
    }
}
