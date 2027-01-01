using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>A browser made from Chromium. It is spoken to with CDP.</summary>
public abstract record ChromiumBrowser : BrowserService
{
    private protected ChromiumBrowser() { }

    /// <summary>
    /// Whether the browser also confines its own pages, which needs rights most sandboxes do not give: it does not start in a container, or as
    /// root. Without it the environment's sandbox is the one wall between a bad page and what else is in this browser, the other
    /// conversations' logins among it. Give users who must not trust each other a browser each.
    /// </summary>
    public bool OwnSandbox { get; init; }

    private protected static bool IsShell(string path) => System.IO.Path.GetFileNameWithoutExtension(path) == "chrome-headless-shell";

    private protected override async ValueTask<StartedBrowser> StartAsync(IServiceStart start, Place place, string path, CancellationToken cancellationToken)
    {
        if (Window && IsShell(path)) throw new ArgumentException("chrome-headless-shell has no window. Use a full browser, or none.");
        var port = place == Place.Windows && !IsShell(path);
        string[] flags =
        [
            // Its pipe and not a port: nothing else in the sandbox or on the machine can use it. Edge on Windows does not answer there.
            port ? "--remote-debugging-port=0" : "--remote-debugging-pipe",
            .. Window ? Array.Empty<string>() : ["--headless=new"],
            // Most sandboxes have no graphics card. Left to find that out, one with a window on macOS can stand still for 20 seconds.
            .. Window && place == Place.Windows ? Array.Empty<string>() : ["--disable-gpu"],
            "--no-first-run", "--no-default-browser-check",
            "--disable-dev-shm-usage", "--disable-background-networking", "--disable-component-update", "--disable-sync",
            // No crash reporter, which wants names and folders of the system, and not the person's keychain on macOS.
            "--disable-breakpad", "--use-mock-keychain",
            // Only the end of what it prints is kept: the reason it stopped, and not the addresses after it.
            "--enable-logging=stderr", "--disable-in-process-stack-traces",
            .. OwnSandbox ? Array.Empty<string>() : ["--no-sandbox"],
            .. place == Place.Windows ? ["--do-not-de-elevate"] : Array.Empty<string>(),
            "about:blank",
        ];
        var sandbox = await start.OpenSandboxAsync(new()
        {
            // Headless, a full browser asks macOS's window server for the clock of its screen, and crashes without an answer.
            Apps = IsShell(path) ? SandboxApps.None : SandboxApps.WithWindows,
            // On macOS its processes find each other by such a name.
            OwnMachNames = [.. MachNames.Select(static name => name + ".MachPortRendezvousServer.*")],
            Processes =
            [
                new()
                {
                    Name = Process, Pipe = true, TemporaryHome = true, Restart = SandboxProcessRestart.Never,
                    Environment = place == Place.Windows ? new Dictionary<string, string> { ["HPD_BROWSER"] = path, ["HPD_BROWSER_FLAGS"] = string.Join(' ', flags) } : new Dictionary<string, string>(),
                    Command = place == Place.Windows ? PowerShell(PrepareOnWindows + (port ? ListenOnWindows + RelayOnWindows : PipeOnWindows)) : ["/bin/sh", "-c", Prepare + Start, "sh", .. Arguments(path), .. flags],
                },
            ],
        }, cancellationToken).ConfigureAwait(false);

        var files = new SandboxBrowserFiles(sandbox, place == Place.Windows);
        var why = () => WhyAsync(sandbox, Advice);
        return port ? await ListenAsync(BrowserProtocol.Cdp, sandbox, sandbox.OpenPipe(Process), null, files, why, cancellationToken).ConfigureAwait(false) : new PipeBrowser(sandbox.OpenPipe(Process), files, why);
    }

    private protected abstract string[] MachNames { get; }

    /// <summary>What to do about a start that cannot work, in place of the browser's own words.</summary>
    private static string? Advice(string said) =>
        said.Contains("process_singleton", StringComparison.Ordinal) && said.Contains("Permission denied", StringComparison.Ordinal)
            ? "a full browser needs Unix sockets, which a sandbox on this machine does not have together with all of the internet. Use chrome-headless-shell, "
                + "or name the domains the browser may reach: Sandbox = new() { Folders = [], Internet = SandboxInternet.Only(...) }."
        : said.Contains("crashpad", StringComparison.Ordinal) && said.Contains("CreateNamedPipe", StringComparison.Ordinal)
            ? "full Chrome does not start in a sandbox of Windows. Use EdgeBrowser, which is the same engine and can have a window, ChromeBrowser with chrome-headless-shell, or an environment that is a container."
        : null;

    // It reads commands from descriptor 3 and answers on 4. What it prints goes to the errors, whose end is told when it stops.
    private const string Start =
        """

        # A program without an Info.plist has to register with macOS's launch service, which the sandbox rightly refuses, and macOS then
        # ends it. One that has an Info.plist beside it starts without. So it runs from a folder of links with one.
        if [ "$(uname)" = Darwin ] && [ "${browser##*/}" = chrome-headless-shell ]; then
            browser=$(realpath "$browser"); own="$HOME/program"; mkdir -p "$own"
            for file in "${browser%/*}"/*; do ln -sf "$file" "$own/"; done
            rm -f "$own/chrome-headless-shell" "$own/Info.plist"
            cp -c "$browser" "$own/" 2>/dev/null || cp "$browser" "$own/"
            echo '<?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict><key>CFBundleExecutable</key><string>chrome-headless-shell</string><key>CFBundleIdentifier</key><string>org.hpd.browser</string><key>LSBackgroundOnly</key><true/></dict></plist>' > "$own/Info.plist"
            browser="$own/chrome-headless-shell"
        fi
        exec "$browser" --user-data-dir="$HOME/profile" ${HTTP_PROXY:+--proxy-server="$HTTP_PROXY"} "$@" 3<&0 4>&1 </dev/null >&2
        """;

    private static string[] PowerShell(string script) => ["powershell.exe", "-NoProfile", "-NonInteractive", "-InputFormat", "None", "-Command", script];

    /// <summary>What the scripts for Windows begin with.</summary>
    private const string PrepareOnWindows =
        """
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
        $browser = $env:HPD_BROWSER; $profile = "$env:TEMP\profile"
        if (-not [IO.File]::Exists($browser)) { [Console]::Error.WriteLine("there is no program '$browser' that its sandbox can read"); exit 127 }
        $start = New-Object Diagnostics.ProcessStartInfo $browser
        $start.UseShellExecute = $false

        """;

    /// <summary>
    /// What the scripts for Windows end with, for one that listens at a port: it says <c>$port $path</c>, and then is the connection to it.
    /// The port is the sandbox's own; nothing outside can reach it.
    /// </summary>
    private const string RelayOnWindows =
        """

        $output = [Console]::OpenStandardOutput(); $client = New-Object Net.Sockets.TcpClient; $client.NoDelay = $true
        while ($true) { try { $client.Connect('127.0.0.1', $port); break } catch { if ($process.HasExited) { exit $process.ExitCode }; Start-Sleep -Milliseconds 50 } }
        $line = [Text.Encoding]::ASCII.GetBytes("$port $path`n"); $output.Write($line, 0, $line.Length); $output.Flush()
        $in = [Console]::OpenStandardInput().CopyToAsync($client.GetStream()); $out = $client.GetStream().CopyToAsync($output)
        [void][Threading.Tasks.Task]::WaitAny($in, $out)
        if (-not $process.WaitForExit(2000)) { $process.Kill(); $process.WaitForExit() }
        exit $process.ExitCode
        """;

    private const string ArgumentsOnWindows =
        """
        $start.Arguments = "$env:HPD_BROWSER_FLAGS --user-data-dir=`"$profile`""
        if ($env:HTTP_PROXY) { $start.Arguments += " --proxy-server=`"$env:HTTP_PROXY`"" }

        """;

    // There it takes its pipe as the numbers of two handles that it inherits. They are this script's own input and output, which .NET
    // knows and does not show. The script stays until the browser ends, and writes nothing to the output.
    private const string PipeOnWindows = ArgumentsOnWindows +
        """
        function Get-Number($stream) { $stream.GetType().GetField('_handle', 'NonPublic,Instance').GetValue($stream).DangerousGetHandle().ToInt64() }
        $start.Arguments += " --remote-debugging-io-pipes=$(Get-Number ([Console]::OpenStandardInput())),$(Get-Number ([Console]::OpenStandardOutput()))"
        $process = [Diagnostics.Process]::Start($start)
        $process.WaitForExit()
        exit $process.ExitCode
        """;

    // It writes its port and the path to a file when it listens. What it prints must not get between the messages.
    private const string ListenOnWindows = ArgumentsOnWindows +
        """
        $start.RedirectStandardOutput = $true
        $process = [Diagnostics.Process]::Start($start)
        [void]$process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
        $file = "$profile\DevToolsActivePort"; $where = @()
        while ($where.Count -lt 2) { if ($process.HasExited) { exit $process.ExitCode }; Start-Sleep -Milliseconds 50; if ([IO.File]::Exists($file)) { try { $where = [IO.File]::ReadAllLines($file) } catch {} } }
        $port = [int]$where[0]; $path = $where[1]
        """;
}

/// <summary>
/// Chrome or Chromium; headless, <c>chrome-headless-shell</c> before them: that is Chrome without what only a window needs. It starts faster, and
/// it works where full Chrome does not: on Windows itself, and on Linux itself with all of the internet.
/// </summary>
public sealed record ChromeBrowser : ChromiumBrowser
{
    private protected override (string, string[], string[], string[]) Programs => Window
        ? ("Chrome or Chromium", ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser"], [OnMac, ChromiumOnMac], [.. OnWindows("Google\\Chrome"), .. OnWindows("Chromium")])
        : ("chrome-headless-shell, Chrome or Chromium", ["chrome-headless-shell", "google-chrome", "google-chrome-stable", "chromium", "chromium-browser"], ["chrome-headless-shell", OnMac, ChromiumOnMac],
            ["chrome-headless-shell.exe", InProgramFiles("chrome-headless-shell\\chrome-headless-shell.exe"), .. OnWindows("Google\\Chrome"), .. OnWindows("Chromium")]);

    private protected override string[] MachNames => ["com.google.Chrome", "org.chromium.Chromium"];

    private const string OnMac = "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", ChromiumOnMac = "/Applications/Chromium.app/Contents/MacOS/Chromium";

    private static string InProgramFiles(string path) => System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), path);
    private static string[] OnWindows(string folder) => [InProgramFiles(folder + "\\Application\\chrome.exe")];
}

/// <summary>Microsoft Edge.</summary>
public sealed record EdgeBrowser : ChromiumBrowser
{
    private protected override (string, string[], string[], string[]) Programs => ("Microsoft Edge", ["microsoft-edge", "microsoft-edge-stable"],
        ["/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"],
        [
            .. new[] { System.Environment.SpecialFolder.ProgramFilesX86, System.Environment.SpecialFolder.ProgramFiles }
                .Select(static folder => System.IO.Path.Combine(System.Environment.GetFolderPath(folder), "Microsoft\\Edge\\Application\\msedge.exe")),
        ]);

    private protected override string[] MachNames => ["com.microsoft.edgemac"];
}
