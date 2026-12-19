#nullable enable

using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests.Logging;

/// <summary>
/// The log events of the WebRTC and RTP packages (T-S8 8.1 and 11.1), checked by scanning the sources (no reflection), so a
/// new event in any file is checked without updating a list here: WebRTC owns 5000-5199 (HPD.Calls.WebRTC 5000-5149,
/// HPD.Media.WebRTC 5150-5199), the audio pipeline owns 5200-5399, the WebRTC peer connection (HPD.Media.WebRTC, including
/// TURN over TCP and TLS) owns 5700-5799, and the RTP transport owns 5800-5899.
/// </summary>
public sealed partial class WebRtcLoggingSourceTests
{
    private static readonly (string Project, (int First, int Last)[] Ids)[] Ranges =
    [
        ("HPD-Calls.WebRTC", [(5000, 5149)]),
        ("HPD-Media.WebRTC", [(5150, 5199), (5700, 5799)]),
        ("HPD-Audio.Rtp", [(5200, 5399)]),
        ("HPD-Media.RtpTransport", [(5800, 5899)])
    ];

    [Fact]
    public void EventIdsAreExplicitUniqueAndInEachPackagesRange()
    {
        List<(string Project, string File, int Id, string Name)> events = [];
        foreach ((string project, (int First, int Last)[] ids) in Ranges)
        {
            foreach (string file in SourceFiles(project))
            {
                string text = File.ReadAllText(file);
                foreach (Match attribute in LoggerMessageAttribute().Matches(text))
                {
                    string arguments = attribute.Groups["args"].Value;
                    Match id = EventIdArgument().Match(arguments);
                    Match name = EventNameArgument().Match(arguments);
                    Assert.True(id.Success, $"{Path.GetFileName(file)}: a [LoggerMessage] without an explicit EventId: {arguments}");
                    Assert.True(name.Success, $"{Path.GetFileName(file)}: a [LoggerMessage] without an EventName: {arguments}");
                    int value = int.Parse(id.Groups[1].Value, CultureInfo.InvariantCulture);
                    Assert.True(
                        ids.Any(range => value >= range.First && value <= range.Last),
                        $"{project}/{Path.GetFileName(file)}: event {value} ({name.Groups[1].Value}) is outside {string.Join(", ", ids.Select(range => $"{range.First}-{range.Last}"))}.");
                    events.Add((project, Path.GetFileName(file), value, name.Groups[1].Value));
                }
            }
        }

        Assert.True(events.Count(e => e.Project == "HPD-Calls.WebRTC") >= 20, "The scan found too few WebRTC events; it is not reading the sources.");
        Assert.True(events.Count(e => e.Project == "HPD-Media.WebRTC") >= 4, "The scan found too few ICE gathering events.");
        Assert.True(events.Count(e => e.Project == "HPD-Audio.Rtp") >= 5, "The scan found too few audio pipeline events.");
        Assert.True(events.Count(e => e.Project == "HPD-Media.RtpTransport") >= 20, "The scan found too few RTP transport events.");
        Assert.Empty(events.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(", ", g.Select(e => e.Name))}"));
        Assert.Empty(events.GroupBy(e => e.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key));
    }

    [Fact]
    public void NoSystemDiagnosticsTraceRemains()
    {
        foreach ((string project, _) in Ranges)
        {
            foreach (string file in SourceFiles(project))
            {
                Assert.DoesNotMatch(TraceCall(), File.ReadAllText(file));
            }
        }
    }

    private static string[] SourceFiles(string project)
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            string candidate = Path.Combine(current.FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia", "src", project);
            if (Directory.Exists(candidate))
            {
                string[] files = Directory.EnumerateFiles(candidate, "*.cs", SearchOption.AllDirectories)
                    .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                   !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                    .ToArray();
                Assert.NotEmpty(files);
                return files;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate the {project} sources from {AppContext.BaseDirectory}");
    }

    [GeneratedRegex(@"\[LoggerMessage\((?<args>[^\]]*?)\)\]", RegexOptions.Singleline)]
    private static partial Regex LoggerMessageAttribute();

    [GeneratedRegex(@"\bEventId\s*=\s*(\d+)")]
    private static partial Regex EventIdArgument();

    [GeneratedRegex("\\bEventName\\s*=\\s*\"([^\"]+)\"")]
    private static partial Regex EventNameArgument();

    [GeneratedRegex(@"\bTrace\.Trace(Error|Warning|Information)\b|System\.Diagnostics\.Trace\.|\bTrace\.WriteLine\b")]
    private static partial Regex TraceCall();
}
