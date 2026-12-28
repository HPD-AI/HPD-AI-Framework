using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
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
// A window is read in thousands of small bus messages: each is taken on the thread that received it, instead of waking
// another. The runtime reads this before its first socket. Nothing here blocks while it waits for an answer.
if (OperatingSystem.IsLinux()) Environment.SetEnvironmentVariable("DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS", "1");
// macOS answers some questions (the keyboard layout) on the main thread only, so that thread is left free for them.
return OperatingSystem.IsMacOS() ? MacKeyboardLayout.Serve(Task.Run(ServeAsync)) : await ServeAsync();

static async Task<int> ServeAsync()
{
    var output = Console.OpenStandardOutput();
    var input = Console.OpenStandardInput();
    Console.SetOut(Console.Error);

    IAccessibilityBackend? a11y = null;
    IInputBackend? keys = null;
    ICaptureBackend? capture = null;
    IWindowSystem? windows = null;
    IDocumentFiles? documents = null;
    try
    {
        var deadline = Deadline.After(TimeSpan.FromSeconds(15));
        if (OperatingSystem.IsLinux())
        {
            // A Wayland session uses the compositor's protocols; otherwise X11. Accessibility first: it tells the other
            // backends which of an application's windows is meant. On X11 the server tells it where frame and client differ.
            var desk = await AtspiBackend.ConnectAsync(deadline, frames: string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ? X11WindowFrames.TryOpen() : null);
            a11y = desk;
            documents = LinuxDocuments.Create(DocumentScope.FromEnvironment());
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            {
                capture = WaylandCaptureBackend.TryOpen(desk);
                keys = WaylandInputBackend.TryOpen(capture?.Ledger, desk);
            }
            else
            {
                capture = X11CaptureBackend.TryOpen(desk);
                keys = X11InputBackend.TryOpen(capture?.Ledger, desk);
            }
            windows = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ? X11WindowSystem.TryOpen(desk) : WaylandWindowSystem.TryOpen(desk);
        }
        else if (OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            a11y = await UiaBackend.ConnectAsync(deadline);
            documents = WindowsDocuments.Create(DocumentScope.FromEnvironment());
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
        }
        else if (OperatingSystem.IsMacOS())
        {
            a11y = AxBackend.Connect();
            documents = new MacDocuments(DocumentScope.FromEnvironment());
            capture = new AxCaptureBackend();
            keys = new AxInputBackend(capture.Ledger);
            windows = new AppKitWindowSystem();
            var onConsole = AxInputBackend.OnConsole();
            Console.Error.WriteLine($"hpd-computer-helper: session on console: {(onConsole is null ? "unknown" : onConsole.Value ? "yes" : "no")}");
        }
        Console.Error.WriteLine($"hpd-computer-helper: accessibility {a11y?.Platform.ToString() ?? "none"}, input [{string.Join(", ", keys?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", capture?.AvailableRoutes.Select(r => r.Id) ?? [])}]");
        Console.Error.WriteLine($"hpd-computer-helper: window system {windows?.System.ToString() ?? "none"} [{string.Join(", ", windows?.Requirements ?? new HashSet<string>())}]");
        await new RemoteDesktopServer(a11y, keys, capture, windows, documents).RunAsync(input, output);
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
