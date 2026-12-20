using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Windows;

// hpd-computer-helper: serves this machine's desktop backends on stdin/stdout. Stdout carries only frames, so every
// diagnostic goes to stderr. Exits when stdin closes (the agent ended the session).
var output = Console.OpenStandardOutput();
var input = Console.OpenStandardInput();
Console.SetOut(Console.Error);

IAccessibilityBackend? a11y = null;
IInputBackend? keys = null;
ICaptureBackend? capture = null;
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
    }
    else if (OperatingSystem.IsWindowsVersionAtLeast(10))
    {
        a11y = await UiaBackend.ConnectAsync(deadline);
        capture = new Win32CaptureBackend();
        keys = new Win32InputBackend(capture.Ledger);
    }
    else if (OperatingSystem.IsMacOS())
    {
        a11y = AxBackend.Connect();
        capture = new AxCaptureBackend();
        keys = new AxInputBackend(capture.Ledger);
        var onConsole = AxInputBackend.OnConsole();
        Console.Error.WriteLine($"hpd-computer-helper: session on console: {(onConsole is null ? "unknown" : onConsole.Value ? "yes" : "no")}");
    }
    Console.Error.WriteLine($"hpd-computer-helper: accessibility {a11y?.Platform.ToString() ?? "none"}, input [{string.Join(", ", keys?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", capture?.AvailableRoutes.Select(r => r.Id) ?? [])}]");
    await new RemoteDesktopServer(a11y, keys, capture).RunAsync(input, output);
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"hpd-computer-helper: {e.GetType().Name}: {e.Message}");
    return 1;
}
finally
{
    if (keys is not null) await keys.DisposeAsync();
    if (capture is not null) await capture.DisposeAsync();
    if (a11y is not null) await a11y.DisposeAsync();
}
