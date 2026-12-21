using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Windows;

// hpd-computer-helper: serves this machine's desktop backends on stdin/stdout. Stdout carries only frames, so every
// diagnostic goes to stderr. Exits when stdin closes (the agent ended the session).
//   hpd-computer-helper --check-permissions    (macOS) prints its Accessibility and Screen Recording, exit 0 when both
//   hpd-computer-helper --request-permissions  (macOS) asks for the missing ones (prompts in its GUI session), then checks
// The two flags are the contract HPD Environment's session account setup uses for a program that needs permissions.
if (args is ["--check-permissions" or "--request-permissions"])
{
    if (!OperatingSystem.IsMacOS()) { Console.WriteLine("permissions: macOS only"); return 2; }
    return Permissions(args[0] == "--request-permissions");
}
var output = Console.OpenStandardOutput();
var input = Console.OpenStandardInput();
Console.SetOut(Console.Error);

IAccessibilityBackend? a11y = null;
IInputBackend? keys = null;
ICaptureBackend? capture = null;
IWindowSystem? windows = null;
try
{
    var deadline = Deadline.After(TimeSpan.FromSeconds(15));
    if (OperatingSystem.IsLinux())
    {
        // A Wayland session uses the compositor's protocols; otherwise X11. Capture first: on X11 it also tells the
        // accessibility backend where a window manager's frame ends and the client begins.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            capture = WaylandCaptureBackend.TryOpen();
            keys = WaylandInputBackend.TryOpen(capture?.Ledger);
        }
        else
        {
            capture = X11CaptureBackend.TryOpen();
            keys = X11InputBackend.TryOpen(capture?.Ledger);
        }
        a11y = await AtspiBackend.ConnectAsync(deadline, frames: capture as IWindowFrames);
        windows = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ? X11WindowSystem.TryOpen(a11y) : WaylandWindowSystem.TryOpen(a11y);
    }
    else if (OperatingSystem.IsWindowsVersionAtLeast(10))
    {
        a11y = await UiaBackend.ConnectAsync(deadline);
#if WINDOWS
        // Windows.Graphics.Capture first (published for win-*): a window's own pixels, covered or GPU-drawn. It
        // answers for itself whether it works here; GDI is next when it does not.
        IWindowsCaptureRung[] rungs = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
            ? [new HPD.Agent.ToolHarness.Computer.Windows.GraphicsCapture.GraphicsCaptureRung()]
            : [];
        capture = new Win32CaptureBackend(rungs: rungs);
#else
        capture = new Win32CaptureBackend();
#endif
        keys = new Win32InputBackend(capture.Ledger);
        windows = new Win32WindowSystem();
        Console.Error.WriteLine($"hpd-computer-helper: desktop {Win32WindowSystem.Describe()}");
        // Again once the desktop's apps had time to show their windows: a unit's apps start alongside the helper.
        _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => Console.Error.WriteLine($"hpd-computer-helper: desktop after 10 s {Win32WindowSystem.Describe()}"), TaskScheduler.Default);
    }
    else if (OperatingSystem.IsMacOS())
    {
        a11y = AxBackend.Connect();
        capture = new AxCaptureBackend();
        keys = new AxInputBackend(capture.Ledger);
        windows = new AppKitWindowSystem();
        var onConsole = AxInputBackend.OnConsole();
        Console.Error.WriteLine($"hpd-computer-helper: session on console: {(onConsole is null ? "unknown" : onConsole.Value ? "yes" : "no")}");
    }
    Console.Error.WriteLine($"hpd-computer-helper: accessibility {a11y?.Platform.ToString() ?? "none"}, input [{string.Join(", ", keys?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", capture?.AvailableRoutes.Select(r => r.Id) ?? [])}]");
    Console.Error.WriteLine($"hpd-computer-helper: window system {windows?.System.ToString() ?? "none"} [{string.Join(", ", windows?.Requirements ?? new HashSet<string>())}]");
    await new RemoteDesktopServer(a11y, keys, capture, windows).RunAsync(input, output);
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"hpd-computer-helper: {e.GetType().Name}: {e.Message}");
    return 1;
}
finally
{
    if (windows is not null) await windows.DisposeAsync();
    if (keys is not null) await keys.DisposeAsync();
    if (capture is not null) await capture.DisposeAsync();
    if (a11y is not null) await a11y.DisposeAsync();
}

[System.Runtime.Versioning.SupportedOSPlatform("macos")]
static int Permissions(bool request)
{
    if (request) MacPermissions.Request();
    bool ax = MacPermissions.Accessibility, screen = MacPermissions.ScreenRecording;
    var console = AxInputBackend.OnConsole();
    Console.WriteLine($"accessibility: {(ax ? "granted" : "missing")}");
    Console.WriteLine($"screen-recording: {(screen ? "granted" : "missing")}");
    Console.WriteLine($"session-on-console: {(console is null ? "unknown" : console.Value ? "yes" : "no")}");
    return ax && screen ? 0 : 1;
}
