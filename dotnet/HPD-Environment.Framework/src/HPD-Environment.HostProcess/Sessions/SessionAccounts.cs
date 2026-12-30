using System.Diagnostics;
using System.Text;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>One readiness check of an agent account: what was checked, whether it passed, what was seen, and the fix.</summary>
public sealed record SessionAccountCheck(string Name, bool Passed, string Detail, string? Fix = null)
{
    public override string ToString() => $"{(Passed ? "ok  " : "FAIL")} {Name}: {Detail}{(Passed || Fix is null ? "" : $" ({Fix})")}";
}

/// <summary>Whether an account can serve as a session account (<see cref="ProcessInteractivePolicy.SessionAccount"/>).</summary>
public sealed record SessionAccountReadiness(string Account, IReadOnlyList<SessionAccountCheck> Checks)
{
    public bool Ready => Checks.All(c => c.Passed);

    /// <summary>The first failing check, with its fix; null when ready.</summary>
    public SessionAccountCheck? FirstProblem => Checks.FirstOrDefault(c => !c.Passed);

    public override string ToString() => string.Join(System.Environment.NewLine, Checks);
}

/// <summary>A program to run in the account's session as part of the check: it passes when it exits 0.</summary>
/// <param name="Name">What it checks, as reported.</param>
/// <param name="Command">The program and its arguments, run as the account, in its session, without confinement.</param>
/// <param name="Fix">What to do when it fails.</param>
public sealed record SessionAccountProbe(string Name, IReadOnlyList<string> Command, string Fix);

/// <summary>The result of a program run in an account's session.</summary>
public sealed record SessionRunResult(int? ExitCode, int? Signal, string Output, string Error);

/// <summary>
/// Agent accounts on macOS: whether one is ready (<see cref="CheckAsync"/>), and running a program in its session
/// (<see cref="RunAsync(string, IReadOnlyList{string}, TimeSpan, CancellationToken)"/>). Setting one up is
/// <c>hpd-session-launcher setup</c> (<see cref="SessionAccountSetup"/>).
/// </summary>
public static class SessionAccounts
{
    private const string SetupFix = "run: hpd-session-launcher setup --account {0}";

    /// <summary>
    /// Checks an account from the outside and through its launcher: it exists and is not this user; its launcher is
    /// installed and answers this user; its session is a GUI session and not the one on the console; every other
    /// home is closed to it by ACL; and each probe (a program that needs permissions there, say) passes.
    /// </summary>
    public static async Task<SessionAccountReadiness> CheckAsync(string account, IEnumerable<SessionAccountProbe>? probes = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        var checks = new List<SessionAccountCheck>();
        var fix = string.Format(System.Globalization.CultureInfo.InvariantCulture, SetupFix, account);
        if (!OperatingSystem.IsMacOS())
        {
            checks.Add(new("platform", false, "session accounts are macOS only", "use a desktop unit on Linux or Windows"));
            return new(account, checks);
        }

        var home = Libc.Instance.HomeOf(account);
        checks.Add(home is null
            ? new("account", false, $"there is no local account named {account}", fix)
            : account == System.Environment.UserName
                ? new("account", false, $"{account} is this user; an agent account is another one", "choose another account name")
                : new("account", true, $"{account}, home {home}"));
        if (home is null || account == System.Environment.UserName) return new(account, checks);

        var socket = SessionLauncher.SocketPath(home);
        var installed = File.Exists(socket);
        checks.Add(installed
            ? new("launcher installed", true, socket)
            // launchd opens the socket when the account logs in, so right after setup it is missing too.
            : new("launcher installed", false, $"no launcher socket at {socket}",
                $"if setup has run, log {account} in once (launchd opens the launcher's socket at login); otherwise {fix}"));

        if (installed)
        {
            var answer = await TryRunAsync(socket, ["/bin/launchctl", "managername"], cancellationToken).ConfigureAwait(false);
            switch (answer)
            {
                case { Error: { } error }:
                    var notAllowed = error.Contains("refused by its peer check", StringComparison.Ordinal);
                    checks.Add(new("launcher answers", false, error, notAllowed
                        ? $"this user (uid {GetUid()}) may not start processes there; run setup again from this user"
                        : $"log {account} in once (Fast User Switching, or auto-login) after every restart"));
                    break;
                case { Result: { } r }:
                    checks.Add(new("launcher answers", true, $"started a process as {account}"));
                    var manager = r.Output.Trim();
                    checks.Add(manager == "Aqua"
                        ? new("GUI session", true, "Aqua")
                        : new("GUI session", false, $"the launcher runs in a {manager} session", $"log {account} in at the login window, not over SSH"));
                    break;
            }
        }

        var console = ConsoleOwner();
        checks.Add(console == account
            ? new("off the console", false, $"{account} is the user at the screen", $"switch back to your own account; {account} works behind it")
            : new("off the console", true, $"the console is {console ?? "nobody's"}"));

        var open = OtherHomes(account).Where(h => !ClosedTo(h, account)).ToList();
        checks.Add(open.Count == 0
            ? new("other homes closed", true, "every other home denies it by ACL")
            : new("other homes closed", false, $"{account} can look into {string.Join(", ", open)}", fix));

        if (installed && checks.Find(c => c.Name == "launcher answers")?.Passed == true)
            foreach (var probe in probes ?? [])
            {
                var run = await TryRunAsync(socket, probe.Command, cancellationToken).ConfigureAwait(false);
                checks.Add(run.Result is { ExitCode: 0 } ok
                    ? new(probe.Name, true, OneLine(ok.Output))
                    : new(probe.Name, false, run.Error ?? OneLine(run.Result!.Output + run.Result.Error), probe.Fix));
            }

        return new(account, checks);
    }

    /// <summary>Runs a program as the account in its GUI session, through its launcher, and waits for it.</summary>
    public static Task<SessionRunResult> RunAsync(string account, IReadOnlyList<string> command, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var home = Libc.Instance.HomeOf(account) ?? throw new InvalidOperationException($"There is no local account named {account}.");
        return RunAtAsync(SessionLauncher.SocketPath(home), command, timeout, cancellationToken);
    }

    internal static async Task<SessionRunResult> RunAtAsync(string socketPath, IReadOnlyList<string> command, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        await using var connection = await SessionLauncherConnection.StartAsync(socketPath,
            new SessionStart(command, [], null, RedirectStandardInput: false, MergeStandardError: false), deadline.Token).ConfigureAwait(false);
        var output = new StringBuilder();
        var error = new StringBuilder();
        await foreach (var ev in connection.ReadEventsAsync(deadline.Token).ConfigureAwait(false))
            switch (ev)
            {
                case SessionEvent.Output { StandardError: false } o: output.Append(Encoding.UTF8.GetString(o.Bytes)); break;
                case SessionEvent.Output o: error.Append(Encoding.UTF8.GetString(o.Bytes)); break;
                case SessionEvent.Exited x: return new(x.Code, x.Signal, output.ToString(), error.ToString());
                case SessionEvent.Lost: throw new IOException("the session launcher connection ended before the program exited");
            }
        throw new IOException("the session launcher connection ended before the program exited");
    }

    private static async Task<(SessionRunResult? Result, string? Error)> TryRunAsync(string socket, IReadOnlyList<string> command, CancellationToken ct)
    {
        try { return (await RunAtAsync(socket, command, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false), null); }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException) { return (null, e.Message); }
    }

    /// <summary>Every home under /Users but the account's own and the shared ones.</summary>
    internal static IEnumerable<string> OtherHomes(string account) =>
        Directory.Exists("/Users")
            ? Directory.EnumerateDirectories("/Users")
                .Where(d => Path.GetFileName(d) is var n && n != account && n != "Shared" && n != "Guest" && !n.StartsWith('.'))
                .Order(StringComparer.Ordinal)
            : [];

    /// <summary>Whether <c>ls -led</c> of the home shows an entry denying the account a look inside.</summary>
    internal static bool ClosedTo(string home, string account) => DeniesLookingInside(Run("/bin/ls", "-led", home), account);

    /// <summary>Whether an <c>ls -le</c> listing holds a deny entry for the account covering list and search.</summary>
    internal static bool DeniesLookingInside(string listing, string account) =>
        listing.Split('\n').Any(line =>
            line.Contains($"user:{account} deny ", StringComparison.Ordinal) &&
            line.Contains("list", StringComparison.Ordinal) && line.Contains("search", StringComparison.Ordinal));

    private static string? ConsoleOwner() => Run("/usr/bin/stat", "-f", "%Su", "/dev/console").Trim() is { Length: > 0 } o ? o : null;

    private static string Run(string file, params string[] args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return output;
        }
        catch (System.ComponentModel.Win32Exception) { return ""; }
    }

    private static string OneLine(string s) => string.Join("; ", s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static uint GetUid() => Libc.Instance.GetUid();
}
