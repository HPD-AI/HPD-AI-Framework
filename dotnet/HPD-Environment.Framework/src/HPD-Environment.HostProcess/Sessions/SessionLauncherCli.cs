using System.Diagnostics;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// <c>hpd-session-launcher setup | check | remove</c>, run by the user who owns the agent:
/// <list type="bullet">
/// <item><c>setup --account &lt;name&gt; [--grant &lt;program&gt;]... [--sign &lt;identity&gt; [--keychain &lt;path&gt;]] [--password &lt;pw&gt;] [--auto-login] [--yes] [--print] [--no-wait] [--timeout &lt;minutes&gt;]</c>:
/// shows the administrator script (<see cref="SessionAccountSetup.RootScript"/>), runs it with sudo once confirmed,
/// then guides the one login and the permission approvals, and waits until the account is ready. With
/// <c>--sign</c> the launcher and the programs are signed with that identity first (fixed identifiers, hardened
/// runtime), so their grants survive a later build signed the same way; without it they are installed as they
/// are, and an ad-hoc signature is reported, since a rebuild then loses the grants.</item>
/// <item><c>check --account &lt;name&gt; [--grant &lt;installed program&gt;]...</c>: the readiness checks; exit 0 when ready.</item>
/// <item><c>remove --account &lt;name&gt; [--delete-account] [--yes] [--print]</c>: undoes setup.</item>
/// </list>
/// A program given with <c>--grant</c> needs Accessibility and Screen Recording in the session and answers
/// <c>--request-permissions</c> (ask for them, in its session) and <c>--check-permissions</c> (exit 0 when granted),
/// as the computer helper does.
/// </summary>
public static class SessionLauncherCli
{
    public static bool Handles(string[] args) => args is ["setup" or "check" or "remove", ..];

    public static async Task<int> RunAsync(string[] args, TextWriter? output = null)
    {
        var o = output ?? Console.Out;
        if (OperatingSystem.IsWindows()) return await WindowsSessionLauncherCli.RunAsync(args, o).ConfigureAwait(false);
        if (!OperatingSystem.IsMacOS()) { o.WriteLine("hpd-session-launcher: agent accounts are macOS and Windows Server only"); return 2; }
        string? account = null, password = null, sign = null, keychain = null;
        var grants = new List<string>();
        bool yes = false, print = false, wait = true, autoLogin = false, deleteAccount = false;
        var timeout = TimeSpan.FromMinutes(15);
        for (var i = 1; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--account": account = Next(); break;
                case "--grant": grants.Add(Path.GetFullPath(Next())); break;
                case "--password": password = Next(); break;
                case "--sign": sign = Next(); break;
                case "--keychain": keychain = Next(); break;
                case "--auto-login": autoLogin = true; break;
                case "--yes": yes = true; break;
                case "--print": print = true; break;
                case "--no-wait": wait = false; break;
                case "--delete-account": deleteAccount = true; break;
                case "--timeout": timeout = TimeSpan.FromMinutes(double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture)); break;
                default: o.WriteLine($"hpd-session-launcher: unknown argument {args[i]}"); return 2;
            }
        }
        if (account is null) { o.WriteLine("hpd-session-launcher: --account is required"); return 2; }

        try
        {
            return args[0] switch
            {
                "check" => await CheckAsync(account, grants, o).ConfigureAwait(false),
                "remove" => await RunRootAsync(SessionAccountSetup.RemoveScript(account, deleteAccount), null, yes, print, o).ConfigureAwait(false),
                _ => await SetupAsync(account, grants, password, autoLogin, yes, print, wait, timeout, sign, keychain, o).ConfigureAwait(false),
            };
        }
        catch (ArgumentException e)
        {
            o.WriteLine($"hpd-session-launcher: {e.Message}");
            return 2;
        }
    }

    private static async Task<int> SetupAsync(string account, List<string> grants, string? password, bool autoLogin,
        bool yes, bool print, bool wait, TimeSpan timeout, string? sign, string? keychain, TextWriter o)
    {
        var owner = OwnerUid();
        if (owner == 0) { o.WriteLine("hpd-session-launcher: run setup as the user who will own the agent, not as root (it asks for sudo itself)"); return 2; }
        var exists = Libc.Instance.HomeOf(account) is not null;
        var generated = false;
        if (!exists && password is null) { password = SessionAccountSetup.NewPassword(); generated = true; }
        var launcher = System.Environment.ProcessPath ?? throw new InvalidOperationException("cannot tell where this launcher is");
        var sources = grants.Prepend(launcher).ToList();
        if (sign is not null && !print)
        {
            // Signed as this user (the identity is in this user's keychain), in copies, before root installs them.
            var staging = Directory.CreateTempSubdirectory("hpd-setup-");
            var signed = new List<string>();
            foreach (var program in sources)
            {
                var copy = Path.Combine(staging.FullName, Path.GetFileName(program));
                File.Copy(program, copy, overwrite: true);
                var (signedExit, text) = Run("/usr/bin/codesign", SessionAccountSetup.SignArguments(copy, sign, keychain));
                if (signedExit != 0) { o.WriteLine($"hpd-session-launcher: signing {Path.GetFileName(program)} with {sign} failed: {text.Trim()}"); return 1; }
                signed.Add(copy);
            }
            sources = signed;
            o.WriteLine($"Signed {string.Join(", ", sources.Select(Path.GetFileName))} with {sign}.");
        }
        foreach (var program in sources.Where(IsAdHoc))
            o.WriteLine($"warning: {Path.GetFileName(program)} is ad-hoc signed: its permission grants will not survive a rebuild (use --sign <identity>).");
        var options = new SessionAccountSetupOptions(account, owner, sources[0], sources.Skip(1).ToList(), password, autoLogin);
        var script = SessionAccountSetup.RootScript(options);

        o.WriteLine(exists
            ? $"Setting up the existing account {account} as an agent account."
            : $"Creating the agent account {account} (a standard user).");
        var code = await RunRootAsync(script, password, yes, print, o).ConfigureAwait(false);
        if (code != 0 || print) return code;
        if (generated)
        {
            o.WriteLine();
            o.WriteLine($"  The password of {account} is: {password}");
            o.WriteLine("  Keep it: you type it to log the account in (after every restart, unless auto-login is on).");
        }

        var installed = grants.Select(g => SessionAccountSetup.InstalledPath(g)).ToList();
        var probes = Probes(installed);
        var readiness = await SessionAccounts.CheckAsync(account, probes).ConfigureAwait(false);
        if (readiness.Ready) { o.WriteLine(); o.WriteLine(readiness); o.WriteLine($"{account} is ready."); return 0; }
        if (!wait) { o.WriteLine(); o.WriteLine(readiness); return 0; }

        var until = DateTime.UtcNow + timeout;
        o.WriteLine();
        o.WriteLine($"Now log {account} in once:");
        o.WriteLine($"  1. Choose {account} from the user menu in the menu bar (Fast User Switching; turn the menu on in");
        o.WriteLine("     System Settings > Control Center if it is not there) and log in with its password.");
        if (installed.Count > 0)
            o.WriteLine($"  2. In that session, approve Accessibility and Screen Recording for {string.Join(", ", installed.Select(Path.GetFileName))} when asked.");
        o.WriteLine($"  {(installed.Count > 0 ? 3 : 2)}. Switch back to your own account. The agent works in {account}'s session behind yours.");
        o.WriteLine("Waiting...");

        if (!await Until(until, async () => (await SessionAccounts.CheckAsync(account).ConfigureAwait(false))
                .Checks.Any(c => c is { Name: "GUI session", Passed: true })).ConfigureAwait(false))
            return TimedOut(account, o);
        o.WriteLine($"  {account} is logged in.");

        foreach (var program in installed)
        {
            var asked = await SessionAccounts.RunAsync(account, [program, "--request-permissions"], TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            if (asked.ExitCode != 0)
                o.WriteLine($"  {Path.GetFileName(program)} asked for its permissions: approve them in System Settings > Privacy & Security, in {account}'s session.");
        }
        if (installed.Count > 0)
        {
            if (!await Until(until, async () => await Task.WhenAll(installed.Select(p =>
                    SessionAccounts.RunAsync(account, [p, "--check-permissions"], TimeSpan.FromSeconds(30)))).ConfigureAwait(false)
                is var results && results.All(r => r.ExitCode == 0)).ConfigureAwait(false))
                return TimedOut(account, o);
            o.WriteLine("  The permissions are granted.");
        }

        if (!await Until(until, async () => (await SessionAccounts.CheckAsync(account).ConfigureAwait(false))
                .Checks.Any(c => c is { Name: "off the console", Passed: true })).ConfigureAwait(false))
            return TimedOut(account, o);

        readiness = await SessionAccounts.CheckAsync(account, probes).ConfigureAwait(false);
        o.WriteLine();
        o.WriteLine(readiness);
        o.WriteLine(readiness.Ready ? $"{account} is ready." : $"{account} is not ready yet.");
        return readiness.Ready ? 0 : 1;
    }

    private static async Task<int> CheckAsync(string account, List<string> grants, TextWriter o)
    {
        var readiness = await SessionAccounts.CheckAsync(account, Probes(grants)).ConfigureAwait(false);
        o.WriteLine(readiness);
        return readiness.Ready ? 0 : 1;
    }

    /// <summary>The permission check for each program that needs them.</summary>
    public static IReadOnlyList<SessionAccountProbe> Probes(IEnumerable<string> programs) =>
        programs.Select(p => new SessionAccountProbe($"permissions of {Path.GetFileName(p)}", [p, "--check-permissions"],
            "approve Accessibility and Screen Recording for it in System Settings > Privacy & Security, in the account's session")).ToList();

    private static async Task<int> RunRootAsync(string script, string? password, bool yes, bool print, TextWriter o)
    {
        var shown = password is null ? script : script.Replace(SessionAccountSetup.Q(password), "'********'", StringComparison.Ordinal);
        if (print || !yes)
        {
            o.WriteLine("This runs as root:");
            o.WriteLine("----------------------------------------------------------------");
            o.Write(shown);
            o.WriteLine("----------------------------------------------------------------");
        }
        if (print) return 0;
        if (!yes)
        {
            o.Write("Run it with sudo? [y/N] ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes")) { o.WriteLine("Nothing was changed."); return 1; }
        }
        using var sudo = Process.Start(new ProcessStartInfo("/usr/bin/sudo", ["/bin/bash", "-s"]) { RedirectStandardInput = true })!;
        await sudo.StandardInput.WriteAsync(script).ConfigureAwait(false);
        sudo.StandardInput.Close();
        await sudo.WaitForExitAsync().ConfigureAwait(false);
        if (sudo.ExitCode != 0) o.WriteLine($"The script failed (exit {sudo.ExitCode}); running setup again is safe.");
        return sudo.ExitCode;
    }

    /// <summary>Whether a program is unsigned or ad-hoc signed (its designated requirement is then its own hash).</summary>
    private static bool IsAdHoc(string program)
    {
        var (code, text) = Run("/usr/bin/codesign", ["-dv", program]);
        return code != 0 || text.Contains("Signature=adhoc", StringComparison.Ordinal);
    }

    private static (int Code, string Output) Run(string file, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output.Result + error);
    }

    private static async Task<bool> Until(DateTime until, Func<Task<bool>> done)
    {
        while (DateTime.UtcNow < until)
        {
            try { if (await done().ConfigureAwait(false)) return true; }
            catch (Exception e) when (e is IOException or InvalidOperationException) { }
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        return false;
    }

    private static int TimedOut(string account, TextWriter o)
    {
        o.WriteLine($"Stopped waiting. Finish the steps above, then: hpd-session-launcher check --account {account}");
        return 1;
    }

    /// <summary>The user running setup, also when it runs under sudo.</summary>
    private static uint OwnerUid() =>
        System.Environment.GetEnvironmentVariable("SUDO_UID") is { } s && uint.TryParse(s, out var u) ? u : Libc.Instance.GetUid();
}
