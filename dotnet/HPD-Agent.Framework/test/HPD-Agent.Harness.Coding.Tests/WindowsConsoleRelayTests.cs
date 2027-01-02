using System.Diagnostics;
using FluentAssertions;
using HPD.Agent.ToolHarness.Coding.Debugging.Adapters;
using Xunit;

namespace HPD.Agent.Harness.Coding.Tests;

public sealed class WindowsConsoleRelayTests
{
    // A debugger that answers one message while its program writes to its output, also in the middle of things.
    private const string Debugger = """
        $at = [array]::IndexOf($args, '--connect'); $token = $args[[array]::IndexOf($args, '--auth-token') + 1]
        if ($args -contains '--wrong') { $token = 'wrong' }
        $client = [Net.Sockets.TcpClient]::new('127.0.0.1', [int]$args[$at + 1]); $stream = $client.GetStream()
        $asked = [byte[]]::new(4096); $count = $stream.Read($asked, 0, 4096)
        if ($args -contains '--early') { [Console]::Out.Write('early '); [Console]::Out.Flush(); [Threading.Thread]::Sleep(500) }
        if ($args -contains '--silent') { $client.Close(); [Threading.Thread]::Sleep(5000); exit }
        function Say($text, $extra) {
          $bytes = [Text.Encoding]::UTF8.GetBytes("${extra}Content-Length: $([Text.Encoding]::UTF8.GetByteCount($text))`r`n`r`n$text")
          $stream.Write($bytes, 0, 9); $stream.Flush(); [Threading.Thread]::Sleep(50); $stream.Write($bytes, 9, $bytes.Length - 9); $stream.Flush()
        }
        $out = [Console]::OpenStandardOutput()
        Say '{"seq":1,"type":"response","command":"initialize"}' "Auth-Token: $token`r`n"
        $line = [Text.Encoding]::UTF8.GetBytes("42 ""$([char]0xe9)""`n"); $out.Write($line, 0, $line.Length); $out.Flush()
        $last = [Text.Encoding]::UTF8.GetBytes('the last'); $out.Write($last, 0, $last.Length); $out.Flush()
        Say '{"seq":2,"type":"event","event":"terminated"}'
        if ($args -contains '--busy') { for ($i = 0; $i -lt 100; $i++) { $out.WriteByte(46); $out.Flush(); [Threading.Thread]::Sleep(50) } }
        $count = $stream.Read($asked, 0, 4096)
        """;

    [WindowsOrPowerShellFact]
    public async Task What_a_program_writes_to_its_debuggers_output_becomes_an_event_of_the_protocol()
    {
        var (said, errors) = await RunAsync();

        errors.Should().BeEmpty();
        // The two things it wrote may come as one.
        said.Replace(Frame(Output("42 \\u0022\\u00e9\\u0022\\u000a")) + Frame(Output("the last")), Frame(Output("42 \\u0022\\u00e9\\u0022\\u000athe last"))).Should().Be(
            Frame("""{"seq":1,"type":"response","command":"initialize"}""") +
            Frame(Output("42 \\u0022\\u00e9\\u0022\\u000athe last")) +
            Frame("""{"seq":2,"type":"event","event":"terminated"}"""));
    }

    [WindowsOrPowerShellFact]
    public async Task The_end_of_a_program_is_told_also_while_something_it_started_goes_on_writing()
    {
        var (said, errors) = await RunAsync("--busy");

        errors.Should().BeEmpty();
        said.IndexOf("terminated", StringComparison.Ordinal).Should().BePositive().And.BeLessThan(said.LastIndexOf("\"output\":\".", StringComparison.Ordinal));
    }

    [WindowsOrPowerShellTheory]
    [InlineData("--wrong")]
    [InlineData("--silent")]
    public async Task Who_connects_without_the_token_is_not_listened_to(string token)
    {
        var (said, errors) = await RunAsync(token, "--early");

        said.Should().BeEmpty();
        errors.Should().Be("Something else than the debugger connected.");
    }

    [Fact]
    public void The_debugger_and_its_arguments_are_only_text_for_the_script()
    {
        var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(
            WindowsConsoleRelay.Arguments("C:\\it's \u2019; exit\\d.exe", ["say \"x\\\"", "C:\\a b\\"])[^1])).Split('\n');

        script[0].Should().Be("$command = 'C:\\it''s \u2019\u2019; exit\\d.exe'");
        script[1].Should().Be("""$arguments = '"say \"x\\\"" "C:\a b\\"'""");
    }

    private static string Output(string text) =>
        $$$"""{"seq":0,"type":"event","event":"output","body":{"category":"stdout","output":"{{{text}}}"}}""";

    private static string Frame(string message) => $"Content-Length: {message.Length}\r\n\r\n{message}";

    private static async Task<(string Said, string Errors)> RunAsync(params string[] more)
    {
        string script = Path.Combine(Path.GetTempPath(), $"hpd-debugger-{Guid.NewGuid():N}.ps1");
        await File.WriteAllTextAsync(script, Debugger);
        try
        {
            string shell = WindowsOrPowerShellFactAttribute.Shell!;
            var start = new ProcessStartInfo(shell, WindowsConsoleRelay.Arguments(
                shell, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, .. more]))
            { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var relay = Process.Start(start)!;
            Task<string> said = relay.StandardOutput.ReadToEndAsync(), errors = relay.StandardError.ReadToEndAsync();
            await relay.StandardInput.WriteAsync(Frame("{}"));
            await relay.StandardInput.FlushAsync();
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(more.Length == 0 ? 12 : 30)), relay.WaitForExitAsync());
            relay.StandardInput.Close();
            return (await said.WaitAsync(TimeSpan.FromSeconds(20)), await errors);
        }
        finally { File.Delete(script); }
    }
}

/// <summary>Windows has PowerShell. Elsewhere the test runs where <c>HPD_POWERSHELL</c> names one.</summary>
public sealed class WindowsOrPowerShellFactAttribute : FactAttribute
{
    internal static string? Shell => OperatingSystem.IsWindows()
        ? Path.Combine(System.Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
        : System.Environment.GetEnvironmentVariable("HPD_POWERSHELL");

    public WindowsOrPowerShellFactAttribute()
    {
        if (Shell is null) Skip = "Needs PowerShell.";
    }
}

/// <summary><see cref="WindowsOrPowerShellFactAttribute"/> with data.</summary>
public sealed class WindowsOrPowerShellTheoryAttribute : TheoryAttribute
{
    public WindowsOrPowerShellTheoryAttribute()
    {
        if (WindowsOrPowerShellFactAttribute.Shell is null) Skip = "Needs PowerShell.";
    }
}
