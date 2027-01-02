#nullable enable

namespace HPD.RealtimeMedia.Examples.Tests;

/// <summary>
/// Every example builds with no warnings. File-based apps publish as Native AOT by default, so the trim and AOT analyzers
/// run on every build; <c>-warnaserror</c> does not reach them, so the warnings are read from the build's output.
/// </summary>
public sealed class ExampleBuildTests
{
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(10);

    public static IEnumerable<object[]> Files() => Examples.Files();

    [ExamplesFact]
    public void TheExamplesFolderHoldsTheExpectedExamples()
    {
        string[] files = [.. Examples.Files().Select(row => (string)row[0])];
        Assert.Equal(
            [
                "answer-phone-call.cs", "bridge-call.cs", "browser-client.cs", "dial-and-bridge.cs", "dtmf-ivr.cs", "echo-call.cs", "listen-to-tab.cs",
                "livekit-agent.cs", "livekit-avatar.cs", "livekit-broadcast.cs", "livekit-data.cs", "livekit-dial.cs", "livekit-join-on-demand.cs",
                "livekit-watch-screen.cs", "native-aot.cs", "observability.cs", "own-signaling.cs", "phone-agent.cs", "play-file.cs", "record-call.cs", "relay-only.cs",
                "sip-answer.cs", "sip-dial.cs", "sip-transfer.cs", "tone-call.cs", "two-calls.cs"
            ],
            files);
    }

    [ExamplesTheory]
    [MemberData(nameof(Files))]
    public async Task Example_Builds_WithNoWarnings(string file)
    {
        string path = Examples.PathOf(file);

        // An up-to-date build skips the compiler and so reports no warnings: touching the file makes the example (and only
        // the example, not the library projects it references) compile again.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        (int exitCode, string output) = await DotnetProcess.RunAsync(["build", path, "-nologo"], BuildTimeout);

        Assert.True(exitCode == 0, $"dotnet build {file} exited with {exitCode}:\n{output}");
        IReadOnlyList<string> warnings = Examples.Warnings(output);
        Assert.True(warnings.Count == 0, $"dotnet build {file} reported {warnings.Count} warning(s):\n{string.Join('\n', warnings)}");
    }

    [Fact]
    public void Warnings_AreReadFromEveryMsBuildFormat()
    {
        // Runs without the gate: it checks only how output is parsed.
        string output = """
            /src/examples/a.cs(12,5): warning CS8600: Converting null literal. [/x.csproj]
            /src/examples/a.cs(3,1): warning IL2026: Using member 'X' which has 'RequiresUnreferencedCodeAttribute'.
            /usr/share/dotnet/sdk/Microsoft.Common.targets(10,5): warning MSB3277: Found conflicts.
            warning NU1603: Package X depends on Y (>= 1.0) but Y 1.0 was not found.
            MSBUILD : warning : something general
            Build succeeded.
                0 Warning(s)
                0 Error(s)
            info: a log line that mentions a warning in passing
            """;

        IReadOnlyList<string> warnings = Examples.Warnings(output);

        Assert.Equal(5, warnings.Count);
        Assert.DoesNotContain(warnings, line => line.Contains("Warning(s)", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, line => line.StartsWith("info:", StringComparison.Ordinal));
    }
}
