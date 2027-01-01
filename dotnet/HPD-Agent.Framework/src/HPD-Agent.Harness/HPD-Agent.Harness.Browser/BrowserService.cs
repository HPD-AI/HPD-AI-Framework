using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// A browser of an environment, in a sandbox of its own. It starts when an agent first uses it:
/// <c>environment.Services["browser"] = new ChromeBrowser();</c>
/// </summary>
/// <remarks>
/// An agent with a browser has the browser's internet, whatever its own sandbox allows. The limit belongs here:
/// <c>new ChromeBrowser { Sandbox = new() { Folders = [], Internet = SandboxInternet.Only("*.example.com") } }</c>.
/// It holds for scripts, redirects and downloads too. An environment that says nothing of the internet has none, and then its browser has
/// none either.
/// </remarks>
public abstract record BrowserService : ServiceDefinition<IBrowser>
{
    internal const string Process = "browser";

    private protected BrowserService() => Sandbox = new() { Folders = [], Programs = [] };

    public override string? Feature => "browser";

    /// <summary>The program, as a path in the sandbox; null is the first one found there.</summary>
    public string? Path { get; init; }

    /// <summary>
    /// Whether it has a window. Without one it is headless. On macOS and Windows the window is on the user's screen. On Linux and in a container
    /// it is on a screen of the sandbox's own that nobody sees, for which <c>Xvfb</c> must be there.
    /// </summary>
    public bool Window { get; init; }

    /// <summary>What it is called in messages, and where it is looked for: names of programs, and whole paths.</summary>
    private protected abstract (string Name, string[] Linux, string[] Mac, string[] Windows) Programs { get; }

    private protected abstract ValueTask<StartedBrowser> StartAsync(IServiceStart start, Place place, string path, CancellationToken cancellationToken);

    /// <summary>Whose programs start in the sandbox.</summary>
    private protected enum Place { Linux, Mac, Windows }

    public sealed override async ValueTask<IBrowser> StartAsync(IServiceStart start, CancellationToken cancellationToken = default)
    {
        var place = start.OnThisMachine && OperatingSystem.IsWindows() ? Place.Windows : start.OnThisMachine && OperatingSystem.IsMacOS() ? Place.Mac : Place.Linux;
        // On Linux the script looks: what a container has cannot be seen from here.
        var path = Path ?? (place == Place.Linux ? "" : Find(place == Place.Mac ? Programs.Mac : Programs.Windows)
            ?? throw new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing, $"There is no {Programs.Name} on this machine. Install it, or name it in {GetType().Name}.{nameof(Path)}."));
        var browser = await StartAsync(start, place, path, cancellationToken).ConfigureAwait(false);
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

    private static string? Find(string[] names)
    {
        var folders = (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return names.SelectMany(name => System.IO.Path.IsPathRooted(name) ? [name] : folders.Select(folder => System.IO.Path.Combine(folder, name))).FirstOrDefault(File.Exists);
    }

    /// <summary>The arguments of the scripts for Linux and macOS: the path, whether it has a window, and where to look.</summary>
    private protected string[] Arguments(string path) => [path, Window ? "1" : "", Programs.Name, string.Join('\n', Programs.Linux)];

    /// <summary>What both scripts for Linux and macOS begin with. It leaves the program in <c>browser</c>, a folder of its own in <c>HOME</c>, and a screen.</summary>
    private protected const string Prepare =
        """
        browser=$1; window=$2; called=$3; names=$4; shift 4
        if [ -n "$browser" ]; then
            [ -x "$browser" ] || { echo "there is no program '$browser' in its sandbox" >&2; exit 127; }
        else
            for name in $names; do browser=$(command -v "$name") && break; done
            [ -n "$browser" ] || { echo "there is no $called in its sandbox. Install it, or name it in Path" >&2; exit 127; }
        fi
        # macOS: each line for the system's log asks for a service that the sandbox refuses, tens of thousands of times.
        [ "$(uname)" != Darwin ] || export OS_ACTIVITY_MODE=disable
        # It writes to its home also with a profile elsewhere, and does not start where it cannot.
        temporary="${TMPDIR:-/tmp}"; export HOME="${temporary%/}/hpd-browser"; mkdir -p "$HOME"; unset XDG_CONFIG_HOME XDG_CACHE_HOME XDG_DATA_HOME
        if [ -n "$window" ] && [ "$(uname)" = Linux ]; then
            command -v Xvfb > /dev/null || { echo "a window needs a screen, and there is no Xvfb in its sandbox" >&2; exit 127; }
            Xvfb -displayfd 5 -screen 0 1280x1024x24 -nolisten tcp 5> "$HOME/display" < /dev/null > "$HOME/screen" 2>&1 &
            for try in $(seq 100); do [ -s "$HOME/display" ] && break; sleep 0.05; done
            [ -s "$HOME/display" ] || { echo "the screen for its window did not start: $(tail -c 300 "$HOME/screen")" >&2; exit 126; }
            export DISPLAY=":$(cat "$HOME/display")"; unset WAYLAND_DISPLAY
        fi
        """;

    private protected static string InProgramFiles(string path) =>
        System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), path);

    private protected static string[] PowerShell(string script) => ["powershell.exe", "-NoProfile", "-NonInteractive", "-InputFormat", "None", "-Command", script];

    /// <summary>What the scripts for Windows begin with.</summary>
    private protected const string PrepareOnWindows =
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
    private protected const string RelayOnWindows =
        """

        $output = [Console]::OpenStandardOutput(); $client = New-Object Net.Sockets.TcpClient; $client.NoDelay = $true
        while ($true) { try { $client.Connect('127.0.0.1', $port); break } catch { if ($process.HasExited) { exit $process.ExitCode }; Start-Sleep -Milliseconds 50 } }
        $line = [Text.Encoding]::ASCII.GetBytes("$port $path`n"); $output.Write($line, 0, $line.Length); $output.Flush()
        $in = [Console]::OpenStandardInput().CopyToAsync($client.GetStream()); $out = $client.GetStream().CopyToAsync($output)
        [void][Threading.Tasks.Task]::WaitAny($in, $out)
        if (-not $process.WaitForExit(2000)) { $process.Kill(); $process.WaitForExit() }
        exit $process.ExitCode
        """;

    /// <summary>Why the process is gone. Its messages end a moment before the sandbox knows.</summary>
    private protected static async Task<string> WhyAsync(IServiceSandbox sandbox, Func<string, string?>? advice = null)
    {
        for (var tries = 0; tries < 40; tries++, await Task.Delay(50).ConfigureAwait(false))
        {
            // The pipe is opened already, so this never gives another one; it says what state the process is in.
            try { await sandbox.OpenPipe(Process).DisposeAsync().ConfigureAwait(false); }
            catch (SandboxRequestException refused) when (refused.Code == SandboxErrorCodes.ProcessNotReady) { return advice?.Invoke(refused.Message) ?? refused.Message; }
            catch (SandboxRequestException) { }
        }

        return "it closed its connection.";
    }

    /// <summary>Connects to a browser that listens at a port, and says why when it is not there.</summary>
    private protected static async Task<StartedBrowser> ListenAsync(
        BrowserProtocol protocol, IServiceSandbox sandbox, Stream stream, (int, string)? address, IBrowserFiles files, Func<Task<string>> why, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try { return await SocketBrowser.OpenAsync(protocol, stream, address, files, why, timeout.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var reason = e is EndOfStreamException ? await why().ConfigureAwait(false) : e is OperationCanceledException ? "it did not listen in time." : e.Message;
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new AgentEnvironmentException(EnvironmentErrorCodes.Lost, $"The browser did not start: {reason}");
        }
    }
}
