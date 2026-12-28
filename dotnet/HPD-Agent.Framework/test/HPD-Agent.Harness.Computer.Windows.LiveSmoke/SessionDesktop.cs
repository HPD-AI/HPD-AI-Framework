using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A Windows agent session (<see cref="ProcessInteractivePolicy.SessionAccount"/> on Windows Server): the Host Process
/// unit connects the agent account's Remote Desktop session over loopback, and its launcher starts the fixture and the
/// helper there, as the account. The session is a session of its own: its own WinSta0, a desktop that is drawn and takes
/// input, and its own clipboard. So the whole smoke runs, clipboard included, and none of it reaches this session:
/// the fixture's window is not here, and this session's clipboard is what it was.
/// Not yet confined: the apps run unconfined in the agent's session (AppContainer there is the next step).
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal static partial class SessionDesktop
{
    public static async Task<int> RunAsync(string account, string helper, string fixture, string? record)
    {
        var sentinel = $"hpd console clipboard {Guid.NewGuid():N}";
        if (!SetClipboardText(sentinel)) { Console.WriteLine("LIVE SMOKE FAILED: could not set this session's clipboard (the control)"); return 1; }

        await using var live = await LiveDesktop.OpenAsync(new SessionEnvironment(account)
        {
            Desktops = { [LiveDesktop.Name] = new() { Apps = [new(OpenCheck.App, [fixture]) { StartWithDesktop = true }] } },
        }, helper, TimeSpan.FromSeconds(30));
        var desktop = await live.HelperAsync();
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }

        var window = await LiveDesktop.WindowAsync(desktop.Accessibility, TimeSpan.FromSeconds(60));
        if (window is null)
        {
            var seen = await desktop.Accessibility.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)));
            Console.WriteLine($"  the helper's UI Automation lists {seen.Windows.Count} window(s): {string.Join(", ", seen.Windows.Select(w => $"\"{w.Title.ValueOr("?")}\" pid {w.ProcessId}"))}");
            Console.WriteLine("LIVE SMOKE FAILED: the fixture's window never appeared in the agent's session");
            return 1;
        }

        var fails = 0;
        void Check(bool ok, string what, string detail = "")
        {
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}{(detail.Length > 0 ? $" [{detail}]" : "")}");
            if (!ok) fails++;
        }
        var mine = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        var theirs = ProcessIdToSessionId((uint)window.ProcessId, out var s) ? (int)s : -1;
        Check(theirs >= 0 && theirs != mine, "the fixture runs in another session", $"fixture session {theirs}, this session {mine}");
        Check(FindWindowW(null, FixtureSpec.WindowTitle) == 0, "the fixture's window is not in this session");
        var requirements = desktop.Windows?.Requirements ?? new HashSet<string>();
        Check(requirements.Contains(WindowRequirements.WindowStationPrivate), "the helper's clipboard is its session's own (window_station_private)", string.Join(", ", requirements));
        Console.WriteLine($"  (windows agent session: input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {window.ProcessId})");

        // The whole smoke, as on a desktop someone sits at: foreground input, display capture and the clipboard included.
        var code = await new SmokeRunner(SmokeOs.Windows, desktop.Accessibility, window.ProcessId, desktop.Input, desktop.Capture,
            hiddenDesktop: false, windows: desktop.Windows).RunAsync(record);

        var after = GetClipboardText();
        Check(after == sentinel, "this session's clipboard is untouched by the agent's clipboard writes", after is null ? "unreadable" : after == sentinel ? "the sentinel" : $"\"{after}\"");
        if (fails > 0) { Console.WriteLine("LIVE SMOKE FAILED: the Windows agent session is not separate"); return 1; }
        return code;
    }

    /// <summary>
    /// What the session gives today, said honestly: no confinement, so neither a blocked network nor a filtered environment is asked for (the
    /// provider would refuse them there). <see cref="LocalEnvironment"/> offers no such desktop until its apps can be confined.
    /// </summary>
    private sealed class SessionEnvironment(string account) : ProvisionedEnvironment(null)
    {
        protected override IReadOnlyList<NetworkEgressMode> InternetModes => [NetworkEgressMode.Unrestricted];
        protected override SandboxInternet DesktopInternet => SandboxInternet.All;
        protected override bool DesktopClientsConfined => false;

        protected override ProcessIsolationPolicy BaseIsolation => ProcessIsolationPolicy.Default with
        {
            Mode = ProcessIsolationMode.Disabled,
            Environment = EnvironmentAccessPolicy.Default with { StripUnlistedVariables = false },
            Interactive = ProcessInteractivePolicy.Default with { SessionAccount = account },
        };

        protected override string? RejectDesktop(string name, DesktopDefinition desktop) => null;

        protected override DesktopPlan PlanDesktop(DesktopDefinition desktop, SandboxSessionRequest request) => new(request with
        {
            Isolation = request.Isolation with { Network = NetworkEgressPolicy.Blocked with { Mode = NetworkEgressMode.Unrestricted, RequireProxyMediation = false } },
            Unit = new SandboxUnitRequest
            {
                Services = [.. desktop.Apps.Select(app => new SandboxServiceRequest { Name = app.Name, Command = app.Command, Restart = SandboxServiceRestart.Never })],
            },
        }, Home: null);

        protected override ISandboxProvisioningProvider CreateProvider(SandboxDefinition sandbox) => new HostProcessProviderModule();
        protected override string ExecutionPath(string name, FolderDefinition folder) => folder.Path;
    }

    // This session's clipboard, for the control: plain Win32, no window (OpenClipboard(0) belongs to the task).
    private static unsafe bool SetClipboardText(string text)
    {
        for (var i = 0; i < 20 && !OpenClipboard(0); i++) System.Threading.Thread.Sleep(50);
        try
        {
            if (!EmptyClipboard()) return false;
            var bytes = (nuint)((text.Length + 1) * 2);
            var memory = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, bytes);
            if (memory == 0) return false;
            var p = (char*)GlobalLock(memory);
            text.AsSpan().CopyTo(new Span<char>(p, text.Length));
            p[text.Length] = '\0';
            GlobalUnlock(memory);
            return SetClipboardData(13 /* CF_UNICODETEXT */, memory) != 0;
        }
        finally { CloseClipboard(); }
    }

    private static unsafe string? GetClipboardText()
    {
        for (var i = 0; i < 20 && !OpenClipboard(0); i++) System.Threading.Thread.Sleep(50);
        try
        {
            var data = GetClipboardData(13);
            if (data == 0) return null;
            var p = (char*)GlobalLock(data);
            try { return p is null ? null : new string(p); }
            finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint owner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint memory);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string? className, string windowName);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint pid, out uint session);
}
