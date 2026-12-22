#nullable enable

using System.Text.RegularExpressions;

namespace HPD.Media.Architecture.Tests;

/// <summary>
/// Each package that logs owns ranges of event ids, so that an id names one event across the library. The sources are scanned:
/// every <c>[LoggerMessage]</c> writes its id, and the id lies in a range of its package.
/// </summary>
public sealed partial class EventIdRangeTests
{
    private const string SourceRoot = "dotnet/shared/src/HPD-RealtimeMedia/src";

    // Project folder, first and last id. A package without a row may not log.
    private static readonly (string Project, int First, int Last)[] Ranges =
    [
        ("HPD-Calls", 1000, 1199),
        ("HPD-Media.Sip", 2000, 2999),
        ("HPD-Calls.Sip", 3000, 3299),
        ("HPD-Calls.Carriers", 4000, 4199),
        ("HPD-Calls.Carriers.Twilio", 4200, 4399),
        ("HPD-Calls.WebRTC", 5000, 5149),
        ("HPD-Media.WebRTC", 5150, 5199),
        ("HPD-Audio.Rtp", 5200, 5399),
        ("HPD-Media.LiveKit", 5400, 5499),
        ("HPD-Calls.LiveKit", 5500, 5599),
        ("HPD-Media.Sctp", 5600, 5699),
        ("HPD-Media.WebRTC", 5700, 5799),
        ("HPD-Media.RtpTransport", 5800, 5899),
        ("HPD-Media.LiveKit", 5900, 5949),
        ("HPD-RealtimeMedia.Hosting", 6000, 6099),
        ("HPD-RealtimeMedia.AspNetCore", 6100, 6199),
        ("HPD-Media.Congestion", 7000, 7049),
        ("HPD-Media.Rtp.Video", 7100, 7199),
        // 7200-7299 is kept for the video pipeline.
        ("HPD-Video.Codecs.Vpx", 7300, 7349),
        ("HPD-Video.Codecs.OpenH264", 7350, 7399),
    ];

    [Fact]
    public void Ranges_NameProjectsThatExistAndDoNotOverlap()
    {
        DirectoryInfo source = FindSourceRoot();
        Assert.All(Ranges, range =>
        {
            Assert.True(range.First <= range.Last, $"{range.Project}: {range.First}-{range.Last}");
            Assert.True(Directory.Exists(Path.Combine(source.FullName, range.Project)), $"No project {range.Project}.");
        });

        var ordered = Ranges.OrderBy(static range => range.First).ToArray();
        string[] overlaps = ordered
            .Zip(ordered.Skip(1))
            .Where(static pair => pair.Second.First <= pair.First.Last)
            .Select(static pair => $"{pair.First.Project} {pair.First.First}-{pair.First.Last} and {pair.Second.Project} {pair.Second.First}-{pair.Second.Last}")
            .ToArray();

        Assert.True(overlaps.Length == 0, $"Event id ranges overlap: {string.Join("; ", overlaps)}.");
    }

    [Fact]
    public void EveryLoggerMessage_HasAnIdInItsPackagesRange()
    {
        DirectoryInfo source = FindSourceRoot();
        var violations = new List<string>();
        var logging = new HashSet<string>(StringComparer.Ordinal);
        foreach (DirectoryInfo project in source.EnumerateDirectories())
        {
            foreach (FileInfo file in project.EnumerateFiles("*.cs", SearchOption.AllDirectories).Where(static file => !IsBuildOutput(file.FullName)))
            {
                // Doc comments name the attribute too.
                string code = CommentLine().Replace(File.ReadAllText(file.FullName), string.Empty);
                foreach (Match attribute in LoggerMessageAttribute().Matches(code))
                {
                    logging.Add(project.Name);
                    Match id = EventId().Match(attribute.Groups["arguments"].Value);
                    if (!id.Success)
                    {
                        violations.Add($"{project.Name}/{file.Name}: a [LoggerMessage] without a literal event id");
                        continue;
                    }

                    int value = int.Parse(id.Groups["id"].Value, System.Globalization.CultureInfo.InvariantCulture);
                    if (!Ranges.Any(range => range.Project == project.Name && value >= range.First && value <= range.Last))
                    {
                        violations.Add($"{project.Name}/{file.Name}: event id {value}");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, $"Event ids outside their package's ranges: {string.Join("; ", violations)}.");

        // The scan reads what is there: these packages log today.
        Assert.Contains("HPD-Calls", logging);
        Assert.Contains("HPD-Media.Congestion", logging);
        Assert.Contains("HPD-RealtimeMedia.AspNetCore", logging);
    }

    [Theory]
    [InlineData("[LoggerMessage(EventId = 7100, Level = LogLevel.Debug, Message = \"a) b\")]", "7100")]
    [InlineData("[LoggerMessage(\n    EventId = 7101,\n    Level = LogLevel.Debug)]", "7101")]
    [InlineData("[LoggerMessage(7102, LogLevel.Debug, \"c\")]", "7102")]
    [InlineData("[LoggerMessage(LogLevel.Debug, \"no id\")]", null)]
    public void Patterns_ReadTheIdOfAnAttribute(string source, string? expected)
    {
        Match attribute = LoggerMessageAttribute().Match(source);

        Assert.True(attribute.Success);
        Match id = EventId().Match(attribute.Groups["arguments"].Value);
        Assert.Equal(expected, id.Success ? id.Groups["id"].Value : null);
    }

    // An attribute up to its closing ")]"; string literals are passed over whole, so a ")]" in a message does not end it.
    [GeneratedRegex("""\[\s*LoggerMessage\s*(?:\((?<arguments>(?:"(?:\\.|[^"\\])*"|[^"])*?)\)\s*)?\]""")]
    private static partial Regex LoggerMessageAttribute();

    // Named anywhere in the arguments, or the first positional argument.
    [GeneratedRegex(@"(?:\bEventId\s*=\s*|^\s*)(?<id>\d+)\b")]
    private static partial Regex EventId();

    [GeneratedRegex(@"^\s*//.*$", RegexOptions.Multiline)]
    private static partial Regex CommentLine();

    private static bool IsBuildOutput(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static DirectoryInfo FindSourceRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = new DirectoryInfo(Path.Combine(current.FullName, SourceRoot));
            if (candidate.Exists)
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate HPD-RealtimeMedia source root.");
    }
}
