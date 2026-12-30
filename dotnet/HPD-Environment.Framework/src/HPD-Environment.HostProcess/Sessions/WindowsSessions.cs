using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using HPD.Environment.HostProcess.Platforms.Windows;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// The names and settings of the agent listener and the agent's credential: the parts of a Windows agent session
/// setup and its tests need on any OS (<see cref="WindowsSessionAccountSetup"/>, <see cref="WindowsSessions"/>).
/// </summary>
public static class WindowsAgentListener
{
    /// <summary>The listener setup creates for agent sessions (a WinStations key of its own), and its default port.</summary>
    public const string Name = "HPD-Agent";
    public const int DefaultPort = 3390;
    public const string Key = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\" + Name;

    /// <summary>The credential the RDP client logs the agent account in with (Credential Manager, the owner's).</summary>
    public static string CredentialTarget(string account) => "HPD/session-account/" + account.ToLowerInvariant();

    /// <summary>
    /// The FreeRDP command line for the agent's session: loopback, the agent listener's port, the account's
    /// password, and every redirection off. Above all the clipboard: with it on, rdpclip would join the session's
    /// clipboard to the client's, which is the user's (the listener refuses it too, fDisableClip). The password is
    /// on the command line, which only this user's own processes and administrators can read.
    /// </summary>
    public static IReadOnlyList<string> ClientArguments(string account, string password, int port, string machine, (int Width, int Height) size) =>
    [
        "/v:127.0.0.1", $"/port:{port}", $"/u:{account}", $"/d:{machine}", $"/p:{password}",
        "/sec:nla", "/cert:ignore", $"/size:{size.Width}x{size.Height}", "/bpp:32",
        // Clipboard redirection is on by default: off (the listener refuses it too). Drives, printers, smart cards
        // and the microphone are off unless asked for (/drive, /printer, /smartcard, /microphone); audio is not played.
        "-clipboard", "/audio-mode:2",
        "/log-level:WARN",
    ];
}

/// <summary>One Remote Desktop Services session: its id, its user, and whether it is connected.</summary>
internal sealed record WindowsSessionInfo(int Id, string Station, string? User, string? Domain, WindowsSessionState State);

/// <summary>WTS_CONNECTSTATE_CLASS.</summary>
internal enum WindowsSessionState { Active = 0, Connected = 1, ConnectQuery = 2, Shadow = 3, Disconnected = 4, Idle = 5, Listen = 6, Reset = 7, Down = 8, Init = 9 }

/// <summary>
/// The sessions on this machine (Remote Desktop Services), the agent account's credential, and the RDP client that
/// keeps the agent's session connected. See <see cref="WindowsAgentSession"/>.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsSessions
{
    public static IReadOnlyList<WindowsSessionInfo> List()
    {
        if (!WTSEnumerateSessionsW(0, 0, 1, out var buffer, out var count))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "Could not list the Remote Desktop sessions.");
        try
        {
            var sessions = new List<WindowsSessionInfo>(count);
            var size = Marshal.SizeOf<SessionInfo>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<SessionInfo>(buffer + i * size);
                sessions.Add(new(info.SessionId, Marshal.PtrToStringUni(info.WinStationName) ?? "",
                    Query(info.SessionId, 5 /* WTSUserName */), Query(info.SessionId, 7 /* WTSDomainName */), (WindowsSessionState)info.State));
            }
            return sessions;
        }
        finally { WTSFreeMemory(buffer); }
    }

    /// <summary>The account's session on this machine, if it has one (a user has at most one with the default policy).</summary>
    public static WindowsSessionInfo? Of(string account) =>
        List().FirstOrDefault(s => string.Equals(s.User, account, StringComparison.OrdinalIgnoreCase) &&
                                   string.Equals(s.Domain, System.Environment.MachineName, StringComparison.OrdinalIgnoreCase));

    public static int ConsoleSession => (int)WTSGetActiveConsoleSessionId();

    public static int? SessionOfProcess(int pid) => ProcessIdToSessionId((uint)pid, out var session) ? (int)session : null;

    /// <summary>The local account's SID, or null when there is no such local account.</summary>
    public static SecurityIdentifier? Sid(string account)
    {
        try { return (SecurityIdentifier)new NTAccount(System.Environment.MachineName, account).Translate(typeof(SecurityIdentifier)); }
        catch (IdentityNotMappedException) { return null; }
    }

    /// <summary>
    /// The RDP client: <c>HPD_RDP_CLIENT</c>, else FreeRDP in the install directory, else on PATH (sdl-freerdp,
    /// then wfreerdp). Windows' own client (mstsc) is not used: it refuses a loopback address on the default
    /// port on Windows 11 and Server 2025, always shows a window, and asks its questions in dialogs.
    /// </summary>
    public static string? RdpClient()
    {
        if (System.Environment.GetEnvironmentVariable("HPD_RDP_CLIENT") is { Length: > 0 } configured)
            return File.Exists(configured) ? configured : null;
        // sdl-freerdp first: the client the agent session was proven with on CI (FreeRDP 3.34, on a hidden desktop).
        string[] names = ["sdl-freerdp.exe", "sdl-freerdp3.exe", "wfreerdp.exe", "wfreerdp3.exe"];
        var installed = Path.Combine(WindowsSessionAccountSetup.DefaultInstallDirectory, "freerdp");
        foreach (var name in names)
            if (Path.Combine(installed, name) is var p && File.Exists(p)) return p;
        foreach (var dir in (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in names)
                if (Path.Combine(dir.Trim('"'), name) is var p && File.Exists(p)) return p;
        return null;
    }

    /// <summary>The listener's port, from its key; null when setup has not made it.</summary>
    public static int? ListenerPort()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(WindowsAgentListener.Key);
        return key?.GetValue("PortNumber") is int port ? port : null;
    }

    /// <summary>A value of the agent listener's key (setup's hardening: fDisableClip, fResetBroken...).</summary>
    public static int? ListenerValue(string name)
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(WindowsAgentListener.Key);
        return key?.GetValue(name) is int value ? value : null;
    }

    // Credential Manager (the owner's vault): the agent account's password.

    public static void StorePassword(string account, string password)
    {
        var blob = Encoding.Unicode.GetBytes(password);
        var target = Marshal.StringToHGlobalUni(WindowsAgentListener.CredentialTarget(account));
        var user = Marshal.StringToHGlobalUni(account);
        var data = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, data, blob.Length);
            var credential = new Credential
            {
                Type = 1, // CRED_TYPE_GENERIC
                TargetName = target,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = data,
                Persist = 2, // CRED_PERSIST_LOCAL_MACHINE: this user, this machine
                UserName = user,
            };
            if (!CredWriteW(in credential, 0))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "Could not store the agent account's password.");
        }
        finally
        {
            Marshal.FreeHGlobal(target);
            Marshal.FreeHGlobal(user);
            Marshal.FreeHGlobal(data);
            Array.Clear(blob);
        }
    }

    public static string? ReadPassword(string account)
    {
        if (!CredReadW(WindowsAgentListener.CredentialTarget(account), 1, 0, out var pointer)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return credential.CredentialBlobSize == 0 ? null : Marshal.PtrToStringUni(credential.CredentialBlob, (int)credential.CredentialBlobSize / 2);
        }
        finally { CredFree(pointer); }
    }

    public static void DeletePassword(string account) => CredDeleteW(WindowsAgentListener.CredentialTarget(account), 1, 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        public int SessionId;
        public IntPtr WinStationName;
        public int State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags, Type;
        public IntPtr TargetName, Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias, UserName;
    }

    private static string? Query(int session, int infoClass)
    {
        if (!WTSQuerySessionInformationW(0, session, infoClass, out var buffer, out _)) return null;
        try { return Marshal.PtrToStringUni(buffer) is { Length: > 0 } s ? s : null; }
        finally { WTSFreeMemory(buffer); }
    }

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformationW(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(IntPtr memory);

    [LibraryImport("kernel32.dll")]
    private static partial uint WTSGetActiveConsoleSessionId();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint pid, out uint session);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWriteW(in Credential credential, uint flags);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDeleteW(string target, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(IntPtr buffer);
}

/// <summary>
/// The agent account's session, held connected for one execution unit: an RDP client of this user's, on a desktop
/// of its own that is never shown, logged in to the agent listener on loopback. The session's processes then have
/// a session of their own (its own WinSta0, interactive desktop and clipboard), drawn and with input, because a
/// client is connected (a disconnected session has no display to draw to). Disposing it logs the session off and
/// then ends the client, so the next unit gets a fresh logon.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsAgentSession : IAsyncDisposable
{
    private readonly WindowsRestrictedProcess _client;
    private readonly IDisposable _desktop;
    private readonly Task _log;

    private WindowsAgentSession(string account, SecurityIdentifier sid, int sessionId, WindowsRestrictedProcess client, IDisposable desktop, Task log)
    {
        Account = account;
        Sid = sid;
        SessionId = sessionId;
        _client = client;
        _desktop = desktop;
        _log = log;
    }

    public string Account { get; }
    public SecurityIdentifier Sid { get; }
    public int SessionId { get; }

    /// <summary>Connects the agent's session and waits until its launcher answers on its pipe.</summary>
    public static async Task<WindowsAgentSession> ConnectAsync(string account, TimeSpan timeout, Action<string>? log, CancellationToken ct)
    {
        var sid = WindowsSessions.Sid(account) ?? throw new InvalidOperationException($"There is no local account named {account}.");
        var port = WindowsSessions.ListenerPort()
            ?? throw new InvalidOperationException($"There is no {WindowsAgentListener.Name} listener (run: hpd-session-launcher setup --account {account}).");
        var client = WindowsSessions.RdpClient()
            ?? throw new InvalidOperationException("No RDP client (FreeRDP) was found: set HPD_RDP_CLIENT or install it with setup.");
        var password = WindowsSessions.ReadPassword(account)
            ?? throw new InvalidOperationException($"This user holds no password for {account} (run setup again as this user).");
        if (WindowsSessions.Of(account) is { State: WindowsSessionState.Active } busy)
            throw new InvalidOperationException($"{account}'s session {busy.Id} is already connected (another unit has it).");

        var desktopName = "HPD-RDP-" + Guid.NewGuid().ToString("N");
        var desktop = WindowsLaunchSecurity.CreateSharedDesktop(desktopName);
        WindowsRestrictedProcess? process = null;
        try
        {
            var arguments = WindowsAgentListener.ClientArguments(account, password, port, System.Environment.MachineName, (1280, 800));
            var commandLine = string.Join(" ", arguments.Prepend(client).Select(HostProcessInvocationHandle.QuoteWindowsArgument));
            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry e in System.Environment.GetEnvironmentVariables())
                environment[(string)e.Key] = (string?)e.Value ?? "";
            process = WindowsRestrictedProcess.Start(null, client, commandLine, Path.GetDirectoryName(client)!, environment,
                mergeStandardError: true, appContainer: null, sharedDesktop: desktopName);
            process.StandardInput.Dispose();
            var output = process.StandardOutput;
            var logging = Task.Run(async () =>
            {
                using var reader = new StreamReader(output);
                while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                    log?.Invoke($"rdp client: {line.Replace(password, "********", StringComparison.Ordinal)}");
            }, CancellationToken.None);

            var until = DateTime.UtcNow + timeout;
            string? last = null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (process.ReadExitCode() is { } exit)
                    throw new IOException($"the RDP client exited ({exit:X}) before {account}'s session was up{(last is null ? "" : $"; {last}")}");
                if (WindowsSessions.Of(account) is { State: WindowsSessionState.Active } session)
                {
                    try
                    {
                        await using var pipe = await WindowsSessionPipe.ConnectAsync(account, sid, session.Id, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                        log?.Invoke($"{account}'s session {session.Id} is up and its launcher answers");
                        return new WindowsAgentSession(account, sid, session.Id, process, desktop, logging);
                    }
                    catch (IOException e) { last = e.Message; }
                }
                else last = $"{account} has no active session yet (sessions: {string.Join(", ", WindowsSessions.List().Select(x => $"{x.Id} {x.Station} {x.User ?? "-"} {x.State}"))})";
                if (DateTime.UtcNow > until)
                    throw new TimeoutException($"{account}'s session was not ready within {timeout.TotalSeconds:0} s: {last}");
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
            }
        }
        catch
        {
            process?.Dispose();
            desktop.Dispose();
            throw;
        }
    }

    /// <summary>Starts a process in the session through its launcher.</summary>
    public Task<SessionLauncherConnection> StartAsync(SessionStart start, CancellationToken ct) =>
        SessionLauncherConnection.StartOnPipeAsync(Account, Sid, SessionId, start, ct);

    /// <summary>
    /// Ends the session: the session logs itself off (logoff.exe, through its launcher, as the account: no privilege
    /// is needed for one's own session), then the client goes. Ending only the client would leave the session
    /// disconnected: on Server 2025 the listener's fResetBroken and MaxDisconnectionTime were not honoured (CI), and
    /// the next connection reconnected to the old session.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // Held until logoff exits or the session takes the launcher with it: closing first would kill logoff.
            await using var logoff = await StartAsync(new SessionStart([Path.Combine(System.Environment.SystemDirectory, "logoff.exe")], [], null, false, true), deadline.Token).ConfigureAwait(false);
            await foreach (var _ in logoff.ReadEventsAsync(deadline.Token).ConfigureAwait(false)) { }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or TimeoutException) { }
        for (var until = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < until; await Task.Delay(500).ConfigureAwait(false))
            if (WindowsSessions.List().All(s => s.Id != SessionId || s.State is WindowsSessionState.Down or WindowsSessionState.Init)
                || WindowsSessions.Of(Account) is null)
                break;
        _client.StopProcessTree();
        try { await _log.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (TimeoutException) { }
        _client.Dispose();
        _desktop.Dispose();
    }
}
