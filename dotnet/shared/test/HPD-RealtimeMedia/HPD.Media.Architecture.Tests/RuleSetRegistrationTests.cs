#nullable enable

namespace HPD.Media.Architecture.Tests;

/// <summary>
/// The WebRTC and LiveKit routes answer an offered RTX (<c>AudioSdpFormatRules.WithRtx</c>); SIP shares <c>AudioSdpFormatRules.Default</c>, which has no
/// RTX, so a SIP answer never carries one (design section 7, R13). No source file of the WebRTC and LiveKit routes may pass the rules without RTX where a
/// rule set is meant, and the SIP route may not pass the one with it. The video rules hold no RTX, so the WebRTC and LiveKit routes pass them only
/// composed with the audio rules, and SIP, which has no video, never names them.
/// </summary>
public sealed class RuleSetRegistrationTests
{
    private static readonly string[] WebRtcRoutes =
    [
        "HPD-Media.WebRTC",
        "HPD-Calls.WebRTC",
        "HPD-Media.LiveKit",
        "HPD-Calls.LiveKit"
    ];

    [Fact]
    public void WebRtcAndLiveKitRoutes_NeverPassTheRulesWithoutRtx()
    {
        string[] offenders = SourceFiles(WebRtcRoutes)
            .Where(static file => File.ReadAllText(file).Contains("AudioSdpFormatRules.Default", StringComparison.Ordinal))
            .Select(RelativeName)
            .ToArray();

        Assert.True(offenders.Length == 0, $"These WebRTC or LiveKit sources use AudioSdpFormatRules.Default, which has no RTX: {string.Join(", ", offenders)}.");
    }

    [Fact]
    public void TheWebRtcAndLiveKitCalls_RegisterTheRulesWithRtx()
    {
        foreach (string project in new[] { "HPD-Calls.WebRTC", "HPD-Calls.LiveKit" })
        {
            string[] registering = SourceFiles([project])
                .Where(static file => File.ReadAllText(file).Contains("FormatRules = AudioSdpFormatRules.WithRtx", StringComparison.Ordinal))
                .ToArray();
            Assert.True(registering.Length == 1, $"{project} registers the audio rules with RTX in {registering.Length} places.");
        }
    }

    [Fact]
    public void TheSipRoute_NeverUsesTheRulesWithRtx()
    {
        string[] offenders = SourceFiles(["HPD-Calls.Sip", "HPD-Media.Sip"])
            .Where(static file => File.ReadAllText(file).Contains("WithRtx", StringComparison.Ordinal))
            .Select(RelativeName)
            .ToArray();

        Assert.True(offenders.Length == 0, $"SIP offers and answers stay byte-identical: {string.Join(", ", offenders)} use the rules with RTX.");
    }

    [Fact]
    public void WebRtcAndLiveKitRoutes_NeverPassTheVideoRulesAlone()
    {
        string[] offenders = SourceFiles(WebRtcRoutes)
            .Where(static file => File.ReadAllText(file).Contains("FormatRules = VideoSdpFormatRules", StringComparison.Ordinal))
            .Select(RelativeName)
            .ToArray();

        Assert.True(offenders.Length == 0, $"These sources use the video rules alone, which have no audio and no RTX: {string.Join(", ", offenders)}.");
    }

    [Fact]
    public void TheSipRoute_NeverUsesTheVideoRules()
    {
        string[] offenders = SourceFiles(["HPD-Calls.Sip", "HPD-Media.Sip"])
            .Where(static file => File.ReadAllText(file).Contains("VideoSdpFormatRules", StringComparison.Ordinal))
            .Select(RelativeName)
            .ToArray();

        Assert.True(offenders.Length == 0, $"SIP has no video: {string.Join(", ", offenders)} use the video rules.");
    }

    private static string[] SourceFiles(string[] projects)
    {
        string source = Path.Combine(FindRepositoryRoot().FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia", "src");
        return [.. projects
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(source, project), "*.cs", SearchOption.AllDirectories))
            .Where(static file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];
    }

    private static string RelativeName(string file) => Path.GetFileName(file);

    private static DirectoryInfo FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia", "src")))
            {
                return current;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
