namespace HPD.Environment.HostProcess.Tests;

using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Platforms.Windows;

public sealed class WindowsSandboxSetupTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void ACapability_HasTheIdentityThatWindowsGivesItsName() =>
        // As Windows documents it for a capability of its own.
        Assert.Equal("S-1-15-3-1024-1065365936-1281604716-3511738428-1654721687-432734479-3232135806-4053264122-3456934681",
            WindowsSandboxCapability.Derive("registryRead"));

    [Fact]
    public void TheScript_NamesOurSandboxesOnly_AndIsTakenBackWhole()
    {
        string script = WindowsSandboxSetup.Script([@"C:\Users\it's me\tools\"]);

        Assert.Contains(WindowsSandboxSetup.Capability, script, StringComparison.Ordinal);
        // What is open to every confined app is asked for, and given to none.
        Assert.Equal("if (rule.IdentityReference.Value == \"S-1-15-2-1\" && rule.AccessControlType == AccessControlType.Allow &&",
            Assert.Single(script.Split('\n'), static line => line.Contains("S-1-15-2-1", StringComparison.Ordinal)).Trim());
        Assert.All(script.Split('\n').Where(static line => line.Contains("::Set(", StringComparison.Ordinal) || line.Contains("/grant", StringComparison.Ordinal)),
            static line => Assert.True(line.Contains("$capability", StringComparison.Ordinal) || line.Contains("${capability}", StringComparison.Ordinal) ||
                line.Contains(WindowsSandboxSetup.Capability, StringComparison.Ordinal), line));
        Assert.Contains(@"icacls.exe 'C:\Users\it''s me\tools' /grant", script, StringComparison.Ordinal);
        foreach (string part in new[] { "sandbox-devices.ps1", "sandbox-folders.txt", "sandbox-folders-above.txt", "Devices for HPD sandboxes", @"\\.\NUL", @"\\.\MountPointManager" })
        {
            Assert.Contains(part, script, StringComparison.Ordinal);
            Assert.Contains(part, WindowsSandboxSetup.RemoveScript(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("tools")]
    [InlineData(@"C:\")]
    [InlineData(@"\\server\tools")]
    [InlineData("C:\\tools\n'; Remove-Item C:\\")]
    public void AFolderWithTools_IsNamedByItsFullPath(string folder) =>
        Assert.Throws<ArgumentException>(() => WindowsSandboxSetup.Script([folder]));

    /// <summary>Changes the machine, so it runs only where it is asked for: as an administrator, on a machine that is thrown away.</summary>
    [SkippableFact]
    public async Task DeveloperTools_WorkInTheSandbox_OnceTheMachineIsPrepared()
    {
        Skip.IfNot(OperatingSystem.IsWindows() && System.Environment.GetEnvironmentVariable("HPD_WINDOWS_SANDBOX_SETUP") == "1",
            "Needs Windows, an administrator, and a machine that may be changed.");
        if (!OperatingSystem.IsWindows())
            return;
        Skip.If(WindowsContainer.IsAvailable, "Sandboxes are containers here, which need no preparation.");
        // Not where Windows lets every AppContainer read, as Program Files, but in a folder of its own.
        string[] tools = [.. new[] { "python.exe", "node.exe", "go.exe" }.Select(program =>
            System.Environment.GetEnvironmentVariable("PATH")!.Split(';').First(folder => File.Exists(Path.Combine(folder, program))))
            // Go's tools are beside the folder with its program.
            .Select(static folder => Path.GetFileName(folder) == "bin" ? Path.GetDirectoryName(folder)! : folder)];
        var project = Directory.CreateDirectory(Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), $"hpd-tools-{Guid.NewGuid():N}"));
        try
        {
            File.WriteAllText(Path.Combine(project.FullName, "one.js"), "console.log('node ' + require('./two.js'))");
            File.WriteAllText(Path.Combine(project.FullName, "two.js"), "module.exports = 'works'");
            File.WriteAllText(Path.Combine(project.FullName, "package.json"), """{"name":"x","version":"1.0.0","scripts":{"hi":"node one.js"}}""");
            File.WriteAllText(Path.Combine(project.FullName, "quiet.py"),
                "import subprocess, sys; print('python', subprocess.run([sys.executable, '-c', 'print(1)'], stdout=subprocess.DEVNULL).returncode)");

            var before = WindowsSandboxSetup.Missing();
            string unprepared = await ReportAsync(project.FullName);
            string others = await OthersAsync();
            string setup = await PowerShellAsync(WindowsSandboxSetup.Script(tools));
            string prepared, again, othersThen;
            Dictionary<string, (int? Exit, string Said)> built;
            IReadOnlyList<string> missing;
            try
            {
                missing = WindowsSandboxSetup.Missing();
                prepared = await ReportAsync(project.FullName);
                othersThen = await OthersAsync();
                BuildTools.Write(project.FullName);
                await using (var session = await new LocalEnvironment(project.FullName) { AllowEscape = false, Internet = BuildTools.Packages }
                    .OpenAsync(new EnvironmentOpenRequest { RuntimeId = "build" }))
                    built = await BuildTools.RunAsync(await session.ForAgentAsync(new()), project.FullName);
                again = await PowerShellAsync(WindowsSandboxSetup.Script(tools));
            }
            finally
            {
                setup += await PowerShellAsync(WindowsSandboxSetup.RemoveScript());
            }

            string all = $"Tools: {string.Join("; ", tools)}\nBefore: {string.Join("; ", before)}\n{unprepared}\nSetup: {setup}\n{again}\nPrepared, missing: {string.Join("; ", missing)}\n{prepared}\nOthers before: {others}\nand then: {othersThen}\nBuilt: {BuildTools.Report(built)}";
            output.WriteLine(all);
            Assert.Contains("hpd-session-launcher sandbox setup", unprepared, StringComparison.Ordinal);
            Assert.DoesNotContain("hpd-session-launcher", prepared, StringComparison.Ordinal);
            Assert.True(built.Values.All(static tool => tool.Exit == 0), all);
            Assert.True(others == othersThen && others.Contains("users 0", StringComparison.Ordinal), all);
            Assert.True(before.Count > 0 && missing.Count == 0 && WindowsSandboxSetup.Missing().Count == before.Count, all);
            Assert.True(prepared.Contains("nul: 0", StringComparison.Ordinal) && prepared.Contains("git version", StringComparison.Ordinal) &&
                prepared.Contains("init: 0", StringComparison.Ordinal) && prepared.Contains("commit: 0", StringComparison.Ordinal) &&
                prepared.Contains("node works", StringComparison.Ordinal) && prepared.Contains("npm: 0", StringComparison.Ordinal) &&
                prepared.Contains("python 0", StringComparison.Ordinal), all);
        }
        finally
        {
            // Git's objects are read-only files.
            foreach (var file in project.EnumerateFiles("*", SearchOption.AllDirectories))
                file.Attributes = FileAttributes.Normal;
            project.Delete(recursive: true);
        }
    }

    /// <summary>What a program of low integrity, which is none of ours, can use.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<string> OthersAsync()
    {
        var report = new StringBuilder();
        foreach (var (name, line) in new[] { ("reads nul", "type nul"), ("writes nul", "echo x > nul"), ("drive", @"dir /b C:\"), ("users", @"dir /b C:\Users") })
            report.Append($"{name} {await Platforms.WindowsProcessIsolationBackendTests.RunWithLowIntegrityAsync(line)}; ");
        return report.ToString();
    }

    private static async Task<string> ReportAsync(string folder)
    {
        var environment = new LocalEnvironment(folder) { Internet = SandboxInternet.Blocked, AllowEscape = false };
        await using var session = await ((IAgentEnvironment)environment).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "tools" });
        var commands = (await session.ForAgentAsync(new())).Commands!;
        var report = new StringBuilder();
        foreach (var (name, line) in new[]
        {
            ("nul", "echo x > nul"), ("git", "git --version"), ("init", "git init -q"), ("add", "git add one.js"),
            ("commit", "git -c user.name=x -c user.email=x@example.invalid commit -q -m x"), ("status", "git status --short"),
            ("node", "node one.js"), ("npm", "npm run hi"), ("python", "python quiet.py"),
        })
        {
            var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
            {
                Target = commands.Target,
                Command = new ProcessCommandSpec { FileName = "cmd.exe", Arguments = ["/d", "/c", line] },
                Isolation = commands.Isolation,
            });
            report.AppendLine($"{name}: {result.ExitCode}")
                .AppendLine(Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span))
                .AppendLine(Encoding.UTF8.GetString(result.Output.Stderr.CapturedBytes.Span))
                .AppendLine(string.Concat(result.Diagnostics.Select(static condition => condition.Message)));
        }

        return report.ToString();
    }

    private static async Task<string> PowerShellAsync(string script)
    {
        string file = Path.Combine(Path.GetTempPath(), $"hpd-setup-{Guid.NewGuid():N}.ps1");
        await File.WriteAllTextAsync(file, script, Encoding.UTF8);
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{file}\"")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            string said = $"exit {process.ExitCode} {await output} {await error}";
            Assert.True(process.ExitCode == 0, said);
            return said;
        }
        finally { File.Delete(file); }
    }
}
