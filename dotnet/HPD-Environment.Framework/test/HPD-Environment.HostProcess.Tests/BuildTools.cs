using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

namespace HPD.Environment.HostProcess.Tests;

/// <summary>Small projects that each need a package, built by the machine's own tools in a sandbox that can only reach where packages are.</summary>
internal static class BuildTools
{
    public static readonly SandboxInternet Packages = SandboxInternet.Only(
        "proxy.golang.org", "sum.golang.org", "storage.googleapis.com", "registry.npmjs.org", "api.nuget.org", "*.nuget.org");

    public static readonly (string Name, string Line)[] Lines =
    [
        ("go", "go mod tidy && go build -o out ."), ("npm", "npm install --no-audit --no-fund"), ("dotnet", "dotnet build -v q"),
    ];

    public static void Write(string folder)
    {
        void File(string name, string text)
        {
            string path = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, text);
        }

        File("go/go.mod", "module example.invalid/x\n\ngo 1.21\n");
        File("go/main.go", "package main\n\nimport \"rsc.io/quote\"\n\nfunc main() { println(quote.Go()) }\n");
        File("npm/package.json", """{"name":"x","version":"1.0.0","dependencies":{"is-number":"7.0.0"}}""");
        File("dotnet/x.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net{System.Environment.Version.Major}.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
              <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>
            </Project>
            """);
        File("dotnet/x.cs", "System.Console.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(1));");
        // So that the settings of a folder above do not count.
        File("dotnet/Directory.Build.props", "<Project />");
        File("dotnet/global.json", "{}");
    }

    /// <summary>What each said, after its name and exit code.</summary>
    public static async Task<Dictionary<string, (int? Exit, string Said)>> RunAsync(IAgentEnvironmentAccess access, string folder)
    {
        var commands = access.Commands!;
        var results = new Dictionary<string, (int?, string)>();
        foreach (var (name, line) in Lines)
        {
            var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
            {
                Target = commands.Target,
                Command = new ProcessCommandSpec
                {
                    FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                    Arguments = OperatingSystem.IsWindows() ? ["/d", "/c", line] : ["-c", line],
                    WorkingDirectory = Path.Combine(folder, name),
                },
                Isolation = commands.Isolation,
                Policy = new ProcessInvocationPolicy { Timeout = TimeSpan.FromMinutes(4) },
            });
            results[name] = (result.ExitCode, $"{result.CompletionKind} " + Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span) +
                Encoding.UTF8.GetString(result.Output.Stderr.CapturedBytes.Span) + string.Concat(result.Diagnostics.Select(static condition => condition.Message)));
        }

        return results;
    }

    public static string Report(Dictionary<string, (int? Exit, string Said)> results) =>
        string.Join("\n", results.Select(static pair => $"{pair.Key}: {pair.Value.Exit} {pair.Value.Said}"));
}
