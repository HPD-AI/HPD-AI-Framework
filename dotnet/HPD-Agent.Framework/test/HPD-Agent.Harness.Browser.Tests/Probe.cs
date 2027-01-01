using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Temporary: every browser of a Windows machine in our sandbox.</summary>
public sealed class Probe(ITestOutputHelper output)
{
    private sealed record Any : ServiceDefinition<IServiceSandbox>
    {
        public required string[] Command { get; init; }
        public Dictionary<string, string> Variables { get; init; } = [];
        public override ValueTask<IServiceSandbox> StartAsync(IServiceStart start, CancellationToken ct = default) =>
            start.OpenSandboxAsync(new() { Processes = [new() { Name = "b", Pipe = true, Command = Command, Environment = Variables, Restart = SandboxProcessRestart.Never }] }, ct);
    }

    private const string Files = @"C:\Program Files";
    private static readonly Dictionary<string, string> Paths = new()
    {
        ["shell"] = Files + @"\chrome-headless-shell\chrome-headless-shell.exe", ["chrome"] = Files + @"\Google\Chrome\Application\chrome.exe",
        ["edge"] = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", ["chromium"] = Files + @"\probe-chromium\chrome.exe", ["firefox"] = Files + @"\Mozilla Firefox\firefox.exe",
    };

    public static TheoryData<string, bool, string> Cases()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var w in new[] { false, true })
        {
            data.Add("edge", w, "port"); data.Add("edge", w, "port --in-process-gpu --disable-features=msEdgeStartupBoost,RendererCodeIntegrity"); data.Add("firefox", w, "port");
        }
        return data;
    }

    [SkippableTheory, MemberData(nameof(Cases))]
    public async Task One(string browser, bool window, string more)
    {
        Skip.IfNot(OperatingSystem.IsWindows() && System.Environment.GetEnvironmentVariable("HPD_PROBE") is not null);
        if (!File.Exists(Paths[browser])) { output.WriteLine("PROBE not installed: " + Paths[browser]); return; }
        var line = typeof(ChromeBrowser).GetField("StartOnWindows", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue() as string;
        var flags = "--remote-debugging-pipe --no-first-run --no-default-browser-check --disable-background-networking --disable-component-update --disable-sync --disable-breakpad --enable-logging=stderr --no-sandbox --do-not-de-elevate " + (window ? "" : "--headless=new --disable-gpu ") + more;
        const string port = """
            $ProgressPreference='SilentlyContinue'; $p = "$env:TEMP\p"; [void][IO.Directory]::CreateDirectory($p); $log = "$env:TEMP\log"
            [IO.File]::WriteAllText("$p\user.js", 'user_pref("security.sandbox.content.level",0);user_pref("security.sandbox.gpu.level",0);user_pref("browser.launcherProcess.enabled",false);')
            $env:MOZ_CRASHREPORTER_DISABLE='1'; $env:MOZ_DISABLE_CONTENT_SANDBOX='1'; $env:MOZ_LAUNCHER_PROCESS='0'
            $s = New-Object Diagnostics.ProcessStartInfo $env:HPD_BROWSER; $s.UseShellExecute=$false; $s.RedirectStandardError=$true; $s.RedirectStandardOutput=$true; $s.Arguments = "$env:HPD_BROWSER_FLAGS --remote-debugging-port=9333" + $(if ($env:HPD_BROWSER -like '*firefox*') { " --no-remote --profile `"$p`"" } else { " --user-data-dir=`"$p`"" })
            $q = New-Object Diagnostics.Process; $q.StartInfo = $s; $lines = New-Object Collections.Queue
            Register-ObjectEvent $q ErrorDataReceived -Action { $lines.Enqueue($EventArgs.Data) } -MessageData $lines | Out-Null
            [void]$q.Start(); $t = $q.StandardError.ReadLineAsync(); $said = @(); $answer = 'none'
            for ($i=0; $i -lt 60; $i++) {
                Start-Sleep -Milliseconds 400
                while ($t.IsCompleted -and $t.Result -ne $null) { $said += $t.Result; $t = $q.StandardError.ReadLineAsync(); Start-Sleep -Milliseconds 5 }
                if ($q.HasExited) { $answer = "exit $($q.ExitCode)"; break }
                try { $c = New-Object Net.Sockets.TcpClient; $c.Connect('127.0.0.1', 9333); $n = $c.GetStream(); $b = [Text.Encoding]::ASCII.GetBytes("GET /json/version HTTP/1.1`r`nHost: 127.0.0.1:9333`r`nConnection: close`r`n`r`n"); $n.Write($b,0,$b.Length); $n.ReadTimeout = 4000; $r = New-Object byte[] 400; $k = $n.Read($r,0,400); $answer = "REACHED after $($i*0.4) s: " + [Text.Encoding]::ASCII.GetString($r,0,$k); break } catch { $answer = $_.Exception.Message }
            }
            $b = [Text.Encoding]::UTF8.GetBytes("$answer || said: " + (($said | Select-Object -Last 6) -join ' | ')); $o = [Console]::OpenStandardOutput(); $o.Write($b,0,$b.Length); $o.Flush()
            Get-Process | Where-Object { $_.Id -ne $PID } | Stop-Process -Force -ErrorAction SilentlyContinue; exit 9
            """;
        var environment = new LocalEnvironment { Internet = SandboxInternet.Only("example.com") };
        environment.Services["b"] = new Any
        {
            Sandbox = new() { Folders = [] }, Command = ["powershell.exe", "-NoProfile", "-NonInteractive", "-InputFormat", "None", "-Command", more.StartsWith("port") ? port : line!],
            Variables = new() { ["HPD_BROWSER"] = Paths[browser], ["HPD_BROWSER_FLAGS"] = browser == "firefox" ? (window ? "" : "--headless") : flags.Replace("--remote-debugging-pipe ", "").Replace("port", "") },
        };
        var what = $"{browser} {(window ? "window" : "headless")} {more}";
        await using var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "probe" });
        var service = Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["b"] })).Services);
        var clock = Stopwatch.StartNew();
        var sandbox = (IServiceSandbox)await service.OpenAsync();
        var pipe = sandbox.OpenPipe("b");
        string said;
        try
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"Browser.getVersion\"}\0")); await pipe.FlushAsync();
            var buffer = new byte[65536];
            var n = await pipe.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(45));
            said = n > 0 ? "WORKS " + Encoding.UTF8.GetString(buffer, 0, Math.Min(n, 1500)) : "ended";
        }
        catch (TimeoutException) { said = "never answered"; }
        catch (IOException e) { said = e.Message; }
        if (!said.StartsWith("WORKS"))
            for (var i = 0; i < 40; i++) { try { sandbox.OpenPipe("b").Dispose(); } catch (SandboxRequestException e) when (e.Code == SandboxErrorCodes.ProcessNotReady) { said += " " + e.Message.ReplaceLineEndings(" | "); break; } catch (SandboxRequestException) { } await Task.Delay(50); }
        output.WriteLine($"PROBE {what} [{clock.ElapsedMilliseconds} ms] {(said.Length > 1500 ? said[..1500] : said.ReplaceLineEndings(" "))}");
    }
}
