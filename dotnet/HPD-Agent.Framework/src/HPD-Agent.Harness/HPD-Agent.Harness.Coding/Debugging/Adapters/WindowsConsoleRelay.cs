using System.Text;
using System.Text.RegularExpressions;

namespace HPD.Agent.ToolHarness.Coding.Debugging.Adapters;

/// <summary>
/// For a debugger whose program writes to the debugger's own output on Windows, between and into the messages of the protocol. It runs beside the
/// debugger, which connects to it and speaks over that connection. So what comes from the debugger's output is the program's, and is passed on as
/// an event of the protocol. The debugger shows a token that only the two know, so nobody else can take its place. Written in PowerShell, which
/// every Windows has.
/// </summary>
internal static class WindowsConsoleRelay
{
    internal static DebugAdapterTransportPlan Through(DebugAdapterTransportPlan debugger) => debugger with
    {
        Command = Path.Combine(System.Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
        Arguments = Arguments(debugger.Command!, debugger.Arguments)
    };

    // Without an input format it reads the input itself before it starts.
    internal static string[] Arguments(string command, IReadOnlyList<string> arguments) =>
    [
        "-NoLogo", "-NoProfile", "-NonInteractive", "-InputFormat", "None", "-OutputFormat", "Text", "-EncodedCommand",
        Convert.ToBase64String(Encoding.Unicode.GetBytes(
            $"$command = {Quote(command)}\n$arguments = {Quote(string.Join(' ', arguments.Select(ForWindows)))}\n{Script}"))
    ];

    // The typographic ones end a string of PowerShell too.
    private static string Quote(string text) => $"'{Regex.Replace(text, "['\u2018-\u201b]", "$0$0")}'";

    // Backslashes count double where a quote follows.
    private static string ForWindows(string argument) =>
        $"\"{Regex.Replace(Regex.Replace(argument, @"(\\*)""", @"$1$1\"""), @"\\+$", "$0$0")}\"";

    private const string Script = """
        $ErrorActionPreference = 'Stop'
        $token = [Guid]::NewGuid().ToString('N')
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $listener.Start()
        $start = [Diagnostics.ProcessStartInfo]::new($command, "$arguments --connect $($listener.LocalEndpoint.Port) --auth-token $token")
        $start.UseShellExecute = $false
        $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
        $debugger = [Diagnostics.Process]::Start($start)
        $debugger.StandardInput.Close()
        while (-not $listener.Pending()) {
          if ($debugger.HasExited) { [Console]::Error.Write($debugger.StandardOutput.ReadToEnd() + $debugger.StandardError.ReadToEnd()); exit 1 }
          [Threading.Thread]::Sleep(20)
        }
        $messages = $listener.AcceptTcpClient().GetStream()
        $listener.Stop()
        $client = [Console]::OpenStandardInput().CopyToAsync($messages)
        $answers = [Console]::OpenStandardOutput()
        $latin = [Text.Encoding]::GetEncoding(28591)

        function Send([byte[]] $bytes, [int] $from, [int] $count) {
          $header = $latin.GetBytes("Content-Length: $count`r`n`r`n")
          $answers.Write($header, 0, $header.Length); $answers.Write($bytes, $from, $count); $answers.Flush()
        }
        function Show($category, $text) {
          if (-not $text) { return }
          $text = [regex]::Replace($text, '[^ !#-\[\]-~]', { param($one) '\u{0:x4}' -f [int][char]$one.Value })
          $event = $latin.GetBytes('{"seq":0,"type":"event","event":"output","body":{"category":"' + $category + '","output":"' + $text + '"}}')
          Send $event 0 $event.Length
        }

        $streams = @($messages, $debugger.StandardOutput.BaseStream, $debugger.StandardError.BaseStream)
        $categories = @('', 'stdout', 'stderr')
        $buffers = @(0, 1, 2 | & { process { , [byte[]]::new(65536) } })
        $decoders = @(0, 1, 2 | & { process { [Text.Encoding]::UTF8.GetDecoder() } })
        $reads = [Threading.Tasks.Task[]]::new(3)
        foreach ($i in 0, 1, 2) { $reads[$i] = $streams[$i].ReadAsync($buffers[$i], 0, 65536) }
        $never = [Threading.Tasks.TaskCompletionSource[int]]::new().Task

        function Pass($i) {
          $count = $reads[$i].Result
          if ($count -le 0) { $reads[$i] = $never; return }
          $characters = [char[]]::new($count + 1)
          Show $categories[$i] ([string]::new($characters, 0, $decoders[$i].GetChars($buffers[$i], 0, $count, $characters, 0)))
          $reads[$i] = $streams[$i].ReadAsync($buffers[$i], 0, 65536)
        }
        # What the program has written by now. Something it started may go on writing, and is not waited for.
        function Drain {
          $clock = [Diagnostics.Stopwatch]::StartNew()
          while ($clock.ElapsedMilliseconds -lt 2000) {
            $i = [Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]]@($reads[1], $reads[2]), 200)
            if ($i -lt 0) { return }
            Pass ($i + 1)
          }
        }

        $rest = [byte[]]::new(0); $known = $false
        try {
          for (;;) {
            # Nothing is passed on before the debugger has shown the token.
            $i = [Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]]@($reads[0], $(if ($known) { $reads[1] } else { $never }), $(if ($known) { $reads[2] } else { $never }), $client))
            if ($i -eq 3) { break }
            if ($i -gt 0) { Pass $i; continue }
            if ($reads[0].IsFaulted -or $reads[0].Result -le 0) {
              if (-not $known) { [Console]::Error.Write('Something else than the debugger connected.'); exit 1 }
              Drain; break
            }
            $count = $reads[0].Result
            $all = [byte[]]::new($rest.Length + $count)
            [Array]::Copy($rest, $all, $rest.Length); [Array]::Copy($buffers[0], 0, $all, $rest.Length, $count)
            $at = 0
            for (;;) {
              $text = $latin.GetString($all, $at, [Math]::Min(1024, $all.Length - $at))
              $end = $text.IndexOf("`r`n`r`n", [StringComparison]::Ordinal)
              if ($end -lt 0) { break }
              $header = $text.Substring(0, $end)
              if (-not $known) {
                if (-not $header.Contains("Auth-Token: $token")) { [Console]::Error.Write('Something else than the debugger connected.'); exit 1 }
                $known = $true
              }
              $length = [int][regex]::Match($header, '(?i)Content-Length: *(\d+)').Groups[1].Value
              if ($at + $end + 4 + $length -gt $all.Length) { break }
              $at += $end + 4
              # The program may have written more when its debugger says that it ended.
              if ($length -lt 1000 -and $latin.GetString($all, $at, $length) -match '"event":"terminated"') { Drain }
              Send $all $at $length
              $at += $length
            }
            $rest = [byte[]]::new($all.Length - $at)
            [Array]::Copy($all, $at, $rest, 0, $rest.Length)
            $reads[0] = $messages.ReadAsync($buffers[0], 0, 65536)
          }
        } finally {
          if (-not $debugger.HasExited) { $debugger.Kill() }
        }
        exit 0
        """;
}
