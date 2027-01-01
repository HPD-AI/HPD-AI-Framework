
using System.Text; using HPD.Environment.Contracts; using HPD.Environment.Runtime; using Xunit; using Xunit.Abstractions;
namespace HPD.Agent.Harness.Coding.Tests;
public sealed class TmpWindowsProbe(ITestOutputHelper o)
{
    [Fact]
    public async Task Look()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("hpd-tmp-"); var bin = dir.CreateSubdirectory("bin").FullName;
        string W(string name, string text) { var p = Path.Combine(bin, name); File.WriteAllText(p, text.Replace("\n", "\r\n")); return p; }
        string hi = W("hi.cmd", "@echo off\necho hi %*\n"), exe = W("exe.cmd", "@echo off\ngopls version\n"), full = W("full.cmd", "@echo off\nC:\\Windows\\System32\\whoami.exe\n"), write = W("write.cmd", "@echo off\necho used> \"%~dp0used\"\necho wrote\n"), loud = W("loud.cmd", "echo used> \"%~dp0used2\"\ngopls version\n");
        string cmd = Path.Combine(System.Environment.SystemDirectory, "cmd.exe"), npm = @"C:\npm\prefix\typescript-language-server.cmd";
        await using var session = await RealTools.Environment("here", dir.FullName).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "test" });
        var access = await session.ForAgentAsync(new AgentEnvironmentSettings()); var commands = access.Commands!;
        foreach (var file in new[] { hi, exe, full, write, loud, npm })
            foreach (var call in new[] { new[] { file, "--version" }, [cmd, "/d", "/c", file, "--version"], [cmd, "/d", "/c", "call", file, "--version"] })
                foreach (var limited in new[] { false, true })
                {
                    if (limited && file != exe) continue;
                    string said;
                    try
                    {
                        var r = await commands.Processes.RunAsync(new ProcessInvocationSpec
                        {
                            Target = commands.Target, Role = ProcessRole.Sidecar, Isolation = commands.Isolation,
                            Command = new ProcessCommandSpec { FileName = call[0], Arguments = call[1..], WorkingDirectory = dir.FullName },
                            Limits = limited ? new ProcessLimitSpec(ProcessCount: 4, MemoryBytes: 64L * 1024 * 1024) : null,
                            Policy = ProcessInvocationPolicy.Default with { Timeout = TimeSpan.FromSeconds(20), StopProcessTree = true },
                        });
                        said = $"{r.CompletionKind} {r.ExitCode} out={Encoding.UTF8.GetString(r.Output.Stdout.CapturedBytes.Span).Trim()} err={Encoding.UTF8.GetString(r.Output.Stderr.CapturedBytes.Span).Trim()}";
                    }
                    catch (Exception e) { said = e.GetType().Name + ": " + e.Message; }
                    o.WriteLine($"TEMP {(limited ? "limited " : "")}{string.Join(" ", call)}\n    => {said.ReplaceLineEndings(" / ")}");
                }
    }
}
