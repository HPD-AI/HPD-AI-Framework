using System.Net;
using System.Net.Sockets;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>Firefox. It is spoken to with WebDriver BiDi, which it offers at a port only.</summary>
/// <remarks>
/// On Linux and in a container the port is the sandbox's own. <b>On macOS a sandbox has no network of its own, so every program on the Mac can
/// connect to it while Firefox runs</b>; Firefox refuses web pages that try. Do not use it there on a machine that others work on.
/// <para>On Windows it needs an environment that is a container: its processes find each other by names that a sandbox of Windows refuses.</para>
/// </remarks>
public sealed record FirefoxBrowser : BrowserService
{
    private const int OwnNetworkPort = 9222;

    private protected override (string, string[], string[], string[]) Programs => ("Firefox", ["firefox", "firefox-esr"], ["/Applications/Firefox.app/Contents/MacOS/firefox"],
        ["firefox.exe"]);

    // Firefox confines its own pages, which does not work inside another sandbox. The rest keeps it from asking the person, and from calling home.
    private const string Settings =
        """
        user_pref("security.sandbox.content.level", 0);
        user_pref("security.sandbox.gpu.level", 0);
        user_pref("security.sandbox.socket.process.level", 0);
        user_pref("browser.shell.checkDefaultBrowser", false);
        user_pref("browser.startup.page", 0);
        user_pref("browser.aboutwelcome.enabled", false);
        user_pref("datareporting.policy.dataSubmissionEnabled", false);
        user_pref("app.update.disabledForTesting", true);
        user_pref("network.trr.mode", 5);

        """;

    private protected override async ValueTask<StartedBrowser> StartAsync(IServiceStart start, Place place, string path, CancellationToken cancellationToken)
    {
        if (place == Place.Windows)
            throw new AgentEnvironmentException(EnvironmentErrorCodes.FeatureMissing, "Firefox does not work in a sandbox of Windows. Use EdgeBrowser, which can have a window, ChromeBrowser with chrome-headless-shell, or an environment that is a container.");
        var port = place == Place.Mac ? FreePort() : OwnNetworkPort;
        string[] flags = Window ? [] : ["--headless"];
        var sandbox = await start.OpenSandboxAsync(new()
        {
            Apps = Window ? SandboxApps.WithWindows : SandboxApps.WithoutWindows,
            OwnMachNames = ["org.mozilla.machname.*"],
            OwnPorts = place == Place.Mac ? [port] : [],
            Processes =
            [
                new()
                {
                    // Where the sandbox has a network that can be reached from here, it is, and the pipe only brings what Firefox says. Elsewhere the pipe is the connection.
                    Name = Process, Pipe = true, TemporaryHome = true, Restart = SandboxProcessRestart.Never, Ports = place == Place.Linux ? [port] : [], ReadinessTimeout = TimeSpan.FromSeconds(60),
                    Command = ["/bin/sh", "-c", Prepare + Start, "sh", .. Arguments(path), $"{port}", Settings, .. flags],
                },
            ],
        }, cancellationToken).ConfigureAwait(false);

        var files = new SandboxBrowserFiles(sandbox, windows: false);
        // Opened here once, so that asking why it ended is the same for all.
        var pipe = sandbox.OpenPipe(Process);
        return await ListenAsync(BrowserProtocol.Bidi, sandbox, place == Place.Linux ? await sandbox.ConnectAsync(port, cancellationToken).ConfigureAwait(false) : pipe,
            place == Place.Linux ? (port, "/session") : null, files, () => WhyAsync(sandbox), cancellationToken).ConfigureAwait(false);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private const string Start =
        """

        port=$1; settings=$2; shift 2
        export MOZ_CRASHREPORTER_DISABLE=1 MOZ_DISABLE_CONTENT_SANDBOX=1
        mkdir -p "$HOME/profile"; printf '%s' "$settings" > "$HOME/profile/user.js"
        if [ -n "$HTTP_PROXY" ]; then
            at=${HTTP_PROXY#*://}; at=${at%/}; host=${at%:*}
            for kind in http ssl; do printf 'user_pref("network.proxy.%s", "%s");\nuser_pref("network.proxy.%s_port", %s);\n' $kind "$host" $kind "${at##*:}" >> "$HOME/profile/user.js"; done
            echo 'user_pref("network.proxy.type", 1);' >> "$HOME/profile/user.js"
        fi
        set -- "$browser" "$@" --remote-debugging-port "$port" --profile "$HOME/profile" --no-remote
        [ "$(uname)" = Darwin ] || exec "$@" </dev/null >&2
        # There it cannot be reached from outside the sandbox, so this script is the connection.
        "$@" </dev/null >&2 & firefox=$!
        until nc -z 127.0.0.1 "$port" 2>/dev/null; do kill -0 $firefox 2>/dev/null || { wait $firefox; exit $?; }; sleep 0.05; done
        echo "$port /session"
        nc 127.0.0.1 "$port"
        kill $firefox 2>/dev/null; wait $firefox
        """;
}
