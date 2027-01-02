using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Platforms.MacOS;
using Xunit.Abstractions;

namespace HPD.Environment.HostProcess.Tests;

public sealed class MacBuildToolsTests(ITestOutputHelper output)
{
    /// <summary>Needs the tools and the internet, so it runs where it is asked for.</summary>
    [SkippableFact]
    public async Task BuildTools_GetPackagesAndBuild_AndLeaveNothingInTheHomeFolder()
    {
        Skip.IfNot(OperatingSystem.IsMacOS() && System.Environment.GetEnvironmentVariable("HPD_BUILD_TOOLS") == "1", "Needs macOS with Go, Node.js and .NET, and the internet.");
        var project = Directory.CreateTempSubdirectory("hpd-build-");
        try
        {
            BuildTools.Write(project.FullName);
            Dictionary<string, (int? Exit, string Said)> results;
            string caches;
            await using (var session = await new LocalEnvironment(project.FullName) { AllowEscape = false, Internet = SandboxInternet.All }
                .OpenAsync(new EnvironmentOpenRequest { RuntimeId = "tools" }))
            {
                var access = await session.ForAgentAsync(new());
                var commands = access.Commands!;
                var where = await commands.Processes.RunAsync(new ProcessInvocationSpec
                {
                    Target = commands.Target,
                    Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", "printf %s \"$GOCACHE\""] },
                    Isolation = commands.Isolation,
                });
                caches = Path.GetDirectoryName(System.Text.Encoding.UTF8.GetString(where.Output.Stdout.CapturedBytes.Span))!;
                results = await BuildTools.RunAsync(access, project.FullName);
                output.WriteLine(BuildTools.Report(results));
                Assert.Contains("/hpd-unit-", caches);
                // Not where the user of this machine has set up Go in another way.
                if (MacBuildCaches.Variables(caches, System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), static _ => null, internet: true).ContainsKey("GOPATH"))
                    Assert.True(Directory.Exists(Path.Combine(caches, "go", "pkg", "mod")), caches);
            }

            Assert.False(Directory.Exists(caches));
            Assert.True(results.Values.All(static tool => tool.Exit == 0), BuildTools.Report(results));
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }
}
