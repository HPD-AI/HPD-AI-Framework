using System.Runtime.Versioning;
using System.Text;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// Agent accounts on Windows Server: whether one is ready (<see cref="CheckAsync"/>) and running a program in its
/// session (<see cref="RunAsync"/>). Unlike macOS, where the user logs the account in once and its session stays,
/// a Windows agent session lives while an RDP client is connected to it (<see cref="WindowsAgentSession"/>): the
/// check connects one, runs its probes through the launcher, and ends it.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsSessionAccounts
{
    private const string SetupFix = "run: hpd-session-launcher setup --account {0}";

    /// <summary>How long a session may take to come up: a first logon builds the account's profile.</summary>
    public static readonly TimeSpan SessionTimeout = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Checks an account from the outside and then, when <paramref name="connect"/> is set, from its session: Windows
    /// Server; the account exists and is not this user; the agent listener is there, with the clipboard refused and
    /// broken connections logged off; the launcher is installed; this user holds the account's password; an RDP
    /// client is found; then a session comes up, its launcher answers, it is not the console's, the owner's profile is
    /// closed to it, and each probe passes.
    /// </summary>
    public static async Task<SessionAccountReadiness> CheckAsync(string account, IEnumerable<SessionAccountProbe>? probes = null,
        bool connect = true, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        var fix = string.Format(System.Globalization.CultureInfo.InvariantCulture, SetupFix, account);
        var checks = new List<SessionAccountCheck>();
        var server = IsServer();
        checks.Add(server
            ? new("platform", true, "Windows Server (more than one interactive session)")
            : new("platform", false, "a client edition of Windows runs one interactive session at a time: a second one would take the user's",
                "use Windows Server, or a desktop unit (its clipboard stays refused)"));
        if (!server) return new(account, checks);

        var sid = WindowsSessions.Sid(account);
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User;
        checks.Add(sid is null
            ? new("account", false, $"there is no local account named {account}", fix)
            : sid == me
                ? new("account", false, $"{account} is this user; an agent account is another one", "choose another account name")
                : new("account", true, $"{account}, {sid.Value}"));

        var port = WindowsSessions.ListenerPort();
        checks.Add(port is null
            ? new("listener", false, $"there is no {WindowsAgentListener.Name} listener", fix)
            : new("listener", true, $"{WindowsAgentListener.Name} on port {port}"));
        if (port is not null)
        {
            checks.Add(WindowsSessions.ListenerValue("fDisableClip") == 1
                ? new("clipboard not redirected", true, "the listener refuses clipboard redirection")
                : new("clipboard not redirected", false, "the listener would join the session's clipboard to the client's (the user's)", fix));
            checks.Add(WindowsSessions.ListenerValue("fResetBroken") == 1
                ? new("sessions end with their connection", true, "a broken connection logs the session off")
                : new("sessions end with their connection", false, "a unit's session would outlive it, disconnected", fix));
        }

        var launcher = WindowsSessionAccountSetup.InstalledPath("hpd-session-launcher.exe");
        checks.Add(File.Exists(launcher)
            ? new("launcher installed", true, launcher)
            : new("launcher installed", false, $"no launcher at {launcher}", fix));
        checks.Add(WindowsSessions.ReadPassword(account) is not null
            ? new("password held", true, $"this user's Credential Manager holds {account}'s password")
            : new("password held", false, $"this user holds no password for {account}", $"run setup as this user: {fix} --password <its password>"));
        var client = WindowsSessions.RdpClient();
        checks.Add(client is not null
            ? new("rdp client", true, client)
            : new("rdp client", false, "no FreeRDP client found", "install FreeRDP (sdl-freerdp or wfreerdp) and set HPD_RDP_CLIENT to it"));

        if (!connect || checks.Any(c => !c.Passed)) return new(account, checks);

        WindowsAgentSession session;
        try
        {
            session = await WindowsAgentSession.ConnectAsync(account, SessionTimeout, log, cancellationToken).ConfigureAwait(false);
            checks.Add(new("session", true, $"session {session.SessionId} came up and its launcher answers"));
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            checks.Add(new("session", false, e.Message, "see the RDP client's lines above; is the listener up (TermService restarted after setup)?"));
            return new(account, checks);
        }
        await using (session)
        {
            var console = WindowsSessions.ConsoleSession;
            checks.Add(session.SessionId != console
                ? new("off the console", true, $"session {session.SessionId}; the console is session {console}")
                : new("off the console", false, $"{account}'s session is the console's", $"log {account} off the console"));

            var who = await TryRunAsync(session, ["cmd.exe", "/d", "/c", "echo %USERNAME% %SESSIONNAME%"], cancellationToken).ConfigureAwait(false);
            checks.Add(who.Result is { ExitCode: 0 } r && r.Output.Contains(account, StringComparison.OrdinalIgnoreCase)
                ? new("runs as the account", true, OneLine(who.Result.Output))
                : new("runs as the account", false, who.Error ?? OneLine(who.Result!.Output + who.Result.Error), fix));

            var profile = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
            var look = await TryRunAsync(session, ["cmd.exe", "/d", "/c", $"dir /b \"{profile}\""], cancellationToken).ConfigureAwait(false);
            checks.Add(look.Result is { ExitCode: not 0 }
                ? new("owner's profile closed", true, $"{account} cannot list {profile}")
                : new("owner's profile closed", false, look.Error ?? $"{account} can list {profile}", $"remove the entries that let other users read {profile}"));

            foreach (var probe in probes ?? [])
            {
                var run = await TryRunAsync(session, probe.Command, cancellationToken).ConfigureAwait(false);
                checks.Add(run.Result is { ExitCode: 0 } ok
                    ? new(probe.Name, true, OneLine(ok.Output))
                    : new(probe.Name, false, run.Error ?? OneLine(run.Result!.Output + run.Result.Error), probe.Fix));
            }
        }
        return new(account, checks);
    }

    /// <summary>Connects the account's session, runs a program in it through its launcher, waits for it, and ends the session.</summary>
    public static async Task<SessionRunResult> RunAsync(string account, IReadOnlyList<string> command, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        await using var session = await WindowsAgentSession.ConnectAsync(account, SessionTimeout, null, cancellationToken).ConfigureAwait(false);
        return await RunInAsync(session, command, timeout, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<SessionRunResult> RunInAsync(WindowsAgentSession session, IReadOnlyList<string> command, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        await using var connection = await session.StartAsync(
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

    private static async Task<(SessionRunResult? Result, string? Error)> TryRunAsync(WindowsAgentSession session, IReadOnlyList<string> command, CancellationToken ct)
    {
        try { return (await RunInAsync(session, command, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false), null); }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException) { return (null, e.Message); }
    }

    /// <summary>Whether this is Windows Server (ProductType ServerNT or LanmanNT), which runs more than one interactive session.</summary>
    public static bool IsServer()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ProductOptions");
        return key?.GetValue("ProductType") is string type && !string.Equals(type, "WinNT", StringComparison.OrdinalIgnoreCase);
    }

    private static string OneLine(string s) => string.Join("; ", s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
