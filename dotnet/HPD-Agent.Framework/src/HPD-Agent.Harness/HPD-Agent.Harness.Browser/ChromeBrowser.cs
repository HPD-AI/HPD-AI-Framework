using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// Chrome, Chromium or Edge in a sandbox of its own, without a window. It starts when an agent first uses it:
/// <c>environment.Services["browser"] = new ChromeBrowser();</c>
/// </summary>
/// <remarks>
/// An agent with a browser has the browser's internet, whatever its own sandbox allows. The limit belongs here:
/// <c>new ChromeBrowser { Sandbox = new() { Folders = [], Internet = SandboxInternet.Only("*.example.com") } }</c>.
/// It holds for scripts, redirects and downloads too. An environment that says nothing of the internet has none, and then its browser has
/// none either.
/// <para>On a Mac itself it has to be <c>chrome-headless-shell</c>. So it has to be on Windows itself, in a folder
/// that the sandbox can read, such as one under Program Files.</para>
/// </remarks>
public sealed record ChromeBrowser : ServiceDefinition<IBrowser>
{
    private const string Process = "chrome";

    public ChromeBrowser() => Sandbox = new() { Folders = [] };

    public override string? Feature => "browser";

    /// <summary>
    /// The program, as a path in the sandbox; null is the first one found there, <c>chrome-headless-shell</c> before Chrome, Chromium and
    /// Edge. That one is Chrome without what only a window needs. It starts faster, and it works where the others do not: on this machine
    /// with all of the internet.
    /// </summary>
    public string? Path { get; init; }

    /// <summary>
    /// Whether Chrome also confines its own pages, which needs rights most sandboxes do not give: it does not start in a container, or as
    /// root. Without it the environment's sandbox is the one wall between a bad page and what else is in this browser, the other
    /// conversations' logins among it. Give users who must not trust each other a browser each.
    /// </summary>
    public bool OwnSandbox { get; init; }

    public override async ValueTask<IBrowser> StartAsync(IServiceStart start, CancellationToken cancellationToken = default)
    {
        var windows = OperatingSystem.IsWindows() && start.OnThisMachine;
        string[] flags =
        [
            // Its pipe and not a port: nothing else in the sandbox or on the machine can use it.
            "--headless=new", "--remote-debugging-pipe", "--no-first-run", "--no-default-browser-check", "--disable-gpu",
            "--disable-dev-shm-usage", "--disable-background-networking", "--disable-component-update", "--disable-sync",
            // No crash reporter, which wants names and folders of the system, and not the person's keychain on macOS.
            "--disable-breakpad", "--use-mock-keychain",
            // Only the end of what it prints is kept: the reason it stopped, and not the addresses after it.
            "--enable-logging=stderr", "--disable-in-process-stack-traces",
            .. OwnSandbox ? Array.Empty<string>() : ["--no-sandbox"],
            .. windows ? ["--do-not-de-elevate"] : Array.Empty<string>(),
            "about:blank",
        ];
        var sandbox = await start.OpenSandboxAsync(new()
        {
            // On macOS its processes find each other by this name: the first is Google's builds, the second those of Chromium.
            OwnMachNames = ["com.google.Chrome.MachPortRendezvousServer.*", "org.chromium.Chromium.MachPortRendezvousServer.*"],
            Processes =
            [
                new()
                {
                    Name = Process, Pipe = true, TemporaryHome = true, Restart = SandboxProcessRestart.Never,
                    Environment = windows ? new Dictionary<string, string> { ["HPD_BROWSER"] = Path ?? "", ["HPD_BROWSER_FLAGS"] = string.Join(' ', flags) } : new Dictionary<string, string>(),
                    Command = windows
                        ? ["powershell.exe", "-NoProfile", "-NonInteractive", "-InputFormat", "None", "-Command", StartOnWindows]
                        : ["/bin/sh", "-c", Start, "sh", Path ?? "", .. flags],
                },
            ],
        }, cancellationToken).ConfigureAwait(false);

        var browser = new PipeBrowser(sandbox.OpenPipe(Process), new SandboxBrowserFiles(sandbox, windows), () => WhyAsync(sandbox));
        try
        {
            await browser.GreetAsync(cancellationToken).ConfigureAwait(false);
            return browser;
        }
        catch
        {
            await browser.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Chrome reads commands from descriptor 3 and answers on 4. What it prints goes to the errors, whose end is told when it stops.
    private const string Start =
        """
        browser=$1; shift
        if [ -n "$browser" ]; then
            [ -x "$browser" ] || { echo "there is no program '$browser' in its sandbox" >&2; exit 127; }
        else
            for name in chrome-headless-shell google-chrome google-chrome-stable chromium chromium-browser microsoft-edge ''; do
                [ -n "$name" ] || { echo "there is no Chrome, Chromium or Edge in its sandbox. Install one, or name it in ChromeBrowser.Path" >&2; exit 127; }
                browser=$(command -v "$name") && break
            done
        fi
        # A program without an Info.plist has to register with macOS's launch service, which the sandbox rightly refuses, and macOS then
        # ends it. One that has an Info.plist beside it starts without. So it runs from a folder of links with one.
        if [ "$(uname)" = Darwin ] && [ "${browser##*/}" = chrome-headless-shell ]; then
            browser=$(realpath "$browser"); own="${TMPDIR:-/tmp}/hpd-browser-program"; mkdir -p "$own"
            for file in "${browser%/*}"/*; do ln -sf "$file" "$own/"; done
            rm -f "$own/chrome-headless-shell" "$own/Info.plist"
            cp -c "$browser" "$own/" 2>/dev/null || cp "$browser" "$own/"
            echo '<?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict><key>CFBundleExecutable</key><string>chrome-headless-shell</string><key>CFBundleIdentifier</key><string>org.hpd.browser</string><key>LSBackgroundOnly</key><true/></dict></plist>' > "$own/Info.plist"
            browser="$own/chrome-headless-shell"
        fi
        # It writes to its home also with a profile elsewhere, and does not start where it cannot.
        export HOME="${TMPDIR:-/tmp}/hpd-browser"; mkdir -p "$HOME"; unset XDG_CONFIG_HOME XDG_CACHE_HOME XDG_DATA_HOME
        exec "$browser" --user-data-dir="$HOME/profile" ${HTTP_PROXY:+--proxy-server="$HTTP_PROXY"} "$@" 3<&0 4>&1 </dev/null >&2
        """;

    // There Chrome takes its pipe as the numbers of two handles that it inherits. They are this script's own input and output, which .NET
    // knows and does not show. The script stays until Chrome ends, and writes nothing to the output.
    private const string StartOnWindows =
        """
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
        function Stop-With($why) { [Console]::Error.WriteLine($why); exit 127 }
        $browser = $env:HPD_BROWSER
        if ($browser) { if (-not [IO.File]::Exists($browser)) { Stop-With "there is no program '$browser' that its sandbox can read" } }
        else {
            $browser = @($env:Path -split ';') + "$env:ProgramFiles\chrome-headless-shell" | Where-Object { $_ } | ForEach-Object { [IO.Path]::Combine($_, 'chrome-headless-shell.exe') } | Where-Object { [IO.File]::Exists($_) } | Select-Object -First 1
            if (-not $browser) { Stop-With 'there is no chrome-headless-shell in the folders its sandbox can read. Install it under Program Files, or name it in ChromeBrowser.Path' }
        }
        function Get-Number($stream) { $stream.GetType().GetField('_handle', 'NonPublic,Instance').GetValue($stream).DangerousGetHandle().ToInt64() }
        $start = New-Object Diagnostics.ProcessStartInfo $browser
        $start.UseShellExecute = $false
        $start.Arguments = "$env:HPD_BROWSER_FLAGS --remote-debugging-io-pipes=$(Get-Number ([Console]::OpenStandardInput())),$(Get-Number ([Console]::OpenStandardOutput())) --user-data-dir=`"$env:TEMP\profile`""
        if ($env:HTTP_PROXY) { $start.Arguments += " --proxy-server=`"$env:HTTP_PROXY`"" }
        $process = [Diagnostics.Process]::Start($start)
        $process.WaitForExit()
        exit $process.ExitCode
        """;

    /// <summary>Why the process is gone. The pipe ends a moment before the sandbox knows.</summary>
    private static async Task<string> WhyAsync(IServiceSandbox sandbox)
    {
        for (var tries = 0; tries < 40; tries++, await Task.Delay(50).ConfigureAwait(false))
        {
            // The pipe is opened already, so this never gives another one; it says what state the process is in.
            try { await sandbox.OpenPipe(Process).DisposeAsync().ConfigureAwait(false); }
            catch (SandboxRequestException refused) when (refused.Code == SandboxErrorCodes.ProcessNotReady)
            {
                return refused.Message.Contains("process_singleton", StringComparison.Ordinal) && refused.Message.Contains("Permission denied", StringComparison.Ordinal)
                    ? "full Chrome needs Unix sockets, which a sandbox on this machine does not have together with all of the internet. Install chrome-headless-shell, "
                        + "or name the domains the browser may reach: Sandbox = new() { Folders = [], Internet = SandboxInternet.Only(...) }."
                    : OperatingSystem.IsMacOS() ? $"{refused.Message} On a Mac itself only chrome-headless-shell starts in a sandbox. Others need an environment that is a container or a virtual machine."
                    : refused.Message;
            }
            catch (SandboxRequestException) { }
        }

        return "it closed its connection.";
    }
}
