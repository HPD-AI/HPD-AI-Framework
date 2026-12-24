using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// The wire sends enums as numbers, and most enums are generated in the vocabulary's order: a value added in the middle
/// renumbers the rest, and a helper of the old order is misread without an error. Fixtures/wire-contract.txt records the
/// numbers of the current version, so no such change lands without a new version.
/// </summary>
public class WireContractTests
{
    /// <summary>Every enum the wire sends as a number.</summary>
    private static readonly Type[] Sent =
    [
        typeof(AccessibilityPlatform), typeof(AccessibleAction), typeof(ActionEffect), typeof(CaptureTargetKind), typeof(CommitState),
        typeof(Delivery), typeof(Effect), typeof(EventKind), typeof(EvidenceKind), typeof(FrameKind), typeof(Key), typeof(Modifier),
        typeof(Op), typeof(PointerButton), typeof(Property), typeof(RefusalCode), typeof(Role), typeof(State), typeof(TableOperation),
        typeof(TextOperation), typeof(TypingOutcome), typeof(WindowAttemptKind), typeof(WindowSubject), typeof(WindowSystem),
    ];

    private static string Contract() => string.Join('\n',
        Sent.OrderBy(t => t.Name, StringComparer.Ordinal)
            .SelectMany(t => Enum.GetNames(t).Select(n => $"{t.Name}.{n} = {Convert.ToInt64(Enum.Parse(t, n), System.Globalization.CultureInfo.InvariantCulture)}"))
            .Prepend($"version = {Frames.Version}"));

    [Fact]
    public void An_enum_change_on_the_wire_needs_a_new_version()
    {
        var recorded = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "wire-contract.txt")).ReplaceLineEndings("\n").Trim();
        var now = Contract();
        if (recorded == now) return;
        string[] was = recorded.Split('\n'), has = now.Split('\n');
        var actual = Path.Combine(AppContext.BaseDirectory, "wire-contract.actual.txt");
        File.WriteAllText(actual, now + "\n");
        Assert.Fail($"""
            The numbers on the wire are not those recorded for version {Frames.Version}. A helper and an agent on either side of this
            change would misread each other. Raise Frames.Version above the recorded one, then copy {actual} over Fixtures/wire-contract.txt.
            Gone:  {string.Join("; ", was.Except(has).Take(8))}
            New:   {string.Join("; ", has.Except(was).Take(8))}
            """);
    }

    /// <summary>A set of states is sent as the bits of a 64-bit number.</summary>
    [Fact]
    public void Every_state_has_a_bit() => Assert.All(Enum.GetValues<State>(), s => Assert.InRange((int)s, 0, 63));

    [Fact]
    public void Numbers_and_repeated_strings_come_back()
    {
        int[] numbers = [0, 1, 127, 128, 300, int.MaxValue, -1, int.MinValue];
        string[] strings = ["", "role", "é✓", "role", "", new('x', 5000)];
        var r = new WireIn(new WireOut().List(numbers, (o, n) => o.Int(n)).List(strings, (o, s) => o.Str(s)).NStr(null).NStr("role").Bytes([1, 2]).Bool(true).ToArray());
        Assert.Equal(numbers, r.List(x => x.Int()));
        Assert.Equal(strings, r.List(x => x.Str()));
        Assert.Null(r.NStr());
        Assert.Equal("role", r.NStr());
        Assert.Equal([1, 2], r.Bytes().ToArray());
        Assert.True(r.Bool());
        Assert.Throws<EndOfStreamException>(() => r.Byte());
    }

    private static string Here([CallerFilePath] string path = "") => path;

    [Fact]
    public void Every_enum_the_wire_reads_is_in_the_contract()
    {
        var remote = Path.Combine(Path.GetDirectoryName(Here())!, "../../src/HPD-Agent.Harness/HPD-Agent.Harness.Computer/Remote");
        var source = string.Concat(Directory.GetFiles(remote, "*.cs").Select(File.ReadAllText));
        var read = Regex.Matches(source, @"\(([A-Z]\w+)\)(?:\w+\.)?(?:Int|Byte)\(\)").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Contains(nameof(RefusalCode), read); // the pattern still matches how the wire reads them
        Assert.Empty(read.Except(Sent.Select(t => t.Name)));
    }

    [Fact]
    public async Task A_helper_of_another_version_is_refused_by_name()
    {
        Pipe toHelper = new(), toAgent = new();
        var connect = RemoteDesktop.ConnectAsync(toAgent.Reader.AsStream(), toHelper.Writer.AsStream(), Deadline.After(TimeSpan.FromSeconds(5)));
        var hello = (await Frames.ReadAsync(toHelper.Reader.AsStream(), default))!.Value;
        var old = new WireOut().Byte(0).Int((int)Frames.Version - 1);
        await Frames.WriteAsync(toAgent.Writer.AsStream(), new SemaphoreSlim(1, 1), FrameKind.Response, hello.Id, hello.Op, old, default);
        var refused = await Assert.ThrowsAsync<IOException>(async () => await connect);
        Assert.Contains($"helper protocol {Frames.Version - 1}, expected {Frames.Version}", refused.Message);
    }
}
