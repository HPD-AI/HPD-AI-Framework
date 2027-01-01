using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The note about what changed on the desktop: what is told, once, to whom, and what is not.</summary>
public sealed class DesktopNotesTests
{
    private static readonly ObserveOptions Options = new(TimeSpan.FromSeconds(5), 400);

    /// <summary>Past the time a window just read is not read again.</summary>
    private static Task LaterAsync() => Task.Delay(EventInfo.ReadGap + TimeSpan.FromMilliseconds(50));

    private static Task<string?> Note(ActRunnerTests.Desk desk, ObserveState state, DesktopAwareness level = DesktopAwareness.Full, DesktopWatch? watch = null) =>
        DesktopNotes.ComposeAsync(desk, state, level, Options, watch, default);

    private static async Task<(ActRunnerTests.Desk Desk, ObserveState State, ActHost Host)> StartAsync(Action<ActRunnerTests.Desk>? setup = null)
    {
        var (desk, host) = await ActRunnerTests.StartAsync(setup);
        await host.Observed.Picture.FeedAsync(default);
        desk.Stir();
        return (desk, host.Observed, host);
    }

    [Fact]
    public async Task Nothing_changed_and_nothing_is_said()
    {
        var (desk, state, _) = await StartAsync();
        await LaterAsync();

        (await Note(desk, state)).Should().BeNull();
    }

    [Fact]
    public async Task A_dialog_that_opened_is_told_with_what_is_in_it_once()
    {
        var (desk, state, host) = await StartAsync();
        desk.OpenInFront();

        var note = await Note(desk, state, DesktopAwareness.Windows);

        note.Should().StartWith(DesktopNotes.Header).And.Contain("+ w2 \"Export PDF\" (Editor) opened, in front").And.Contain("Format: PDF");
        (await Note(desk, state, DesktopAwareness.Windows)).Should().BeNull("it was told");
        (await ActRunnerTests.Run(host, null, "w1", new ActCheck { Target = "e4" })).Ok.Should().BeTrue("a window the model was told of stops nothing");
    }

    [Fact]
    public async Task Another_apps_window_is_named_and_never_read()
    {
        var (desk, state, _) = await StartAsync(d => (d.OtherProcess, d.OtherApp) = (9, "Mail"));
        desk.OpenInFront();
        desk.Say("Ann: see you at 8", 9);
        var read = desk.TreesRead;

        var note = await Note(desk, state);

        note.Should().Contain("\"Export PDF\" (Mail)").And.NotContain("Format").And.NotContain("Ann");
        desk.TreesRead.Should().Be(read);
    }

    [Fact]
    public async Task A_window_that_closed_and_the_one_in_front_are_told()
    {
        var (desk, state, _) = await StartAsync();
        desk.OpenInFront();
        await Note(desk, state);

        desk.ToFront(false);
        (await Note(desk, state)).Should().Contain("> w1 \"Report - Editor\" (Editor) is in front now");
        desk.CloseOther();
        (await Note(desk, state)).Should().Contain("- w2 \"Export PDF\" (Editor) closed");
        (await Note(desk, state)).Should().BeNull();
    }

    [Fact]
    public async Task What_an_act_result_showed_is_not_told_again()
    {
        var (desk, state, host) = await StartAsync();
        desk.OnPerform = desk.OpenInFront;

        (await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" })).Windows!.Opened.Should().Equal("w2");
        await LaterAsync();

        (await Note(desk, state)).Should().BeNull();
    }

    [Fact]
    public async Task What_the_app_said_is_told_once_as_its_words()
    {
        var (desk, state, _) = await StartAsync();
        desk.Say("Upload failed");
        await Task.Delay(20);
        desk.Say("Retrying");
        await Task.Delay(20);
        desk.Say("Upload failed");

        var note = await Note(desk, state, DesktopAwareness.Windows);

        note!.Split('\n').Should().ContainSingle(l => l.StartsWith("! Editor said \"Upload failed\", 1 s ago", StringComparison.Ordinal));
        (await Note(desk, state, DesktopAwareness.Windows)).Should().BeNull();
    }

    [Fact]
    public async Task What_changed_in_a_window_it_read_is_told_only_at_full()
    {
        var (desk, state, _) = await StartAsync();
        await LaterAsync();
        desk.Values["n3"] = "Q4 report";
        desk.Stir();

        (await Note(desk, state, DesktopAwareness.Windows)).Should().BeNull();
        (await Note(desk, state)).Should().Contain("~ w1 \"Report - Editor\" (Editor), 1 s ago:").And.Contain("Q4 report");
        await LaterAsync();
        (await Note(desk, state)).Should().BeNull();
    }

    [Fact]
    public async Task A_window_is_read_again_only_when_its_app_was_heard()
    {
        var (desk, state, _) = await StartAsync();
        await LaterAsync();
        await Note(desk, state);
        var read = desk.TreesRead;
        await LaterAsync();

        desk.Stir(process: 9);
        await Note(desk, state);
        desk.TreesRead.Should().Be(read, "another app changed");
        desk.Stir();
        await Note(desk, state);
        desk.TreesRead.Should().Be(read + 1);
    }

    [Fact]
    public async Task What_an_action_changed_late_and_in_silence_is_told_and_looked_for_once()
    {
        var (desk, state, host) = await StartAsync();
        (await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" })).Ok.Should().BeTrue();
        desk.Values["n3"] = "Saved"; // nothing says so
        await LaterAsync();

        (await Note(desk, state)).Should().Contain("Saved");
        var read = desk.TreesRead;
        await LaterAsync();
        (await Note(desk, state)).Should().BeNull();
        desk.TreesRead.Should().Be(read);
    }

    [Fact]
    public async Task Two_conversations_on_one_desktop_each_hear_of_a_change_once()
    {
        var (desk, memory) = (new ActRunnerTests.Desk(), new DesktopConnection(_ => throw new NotSupportedException(), numbers: new()));
        memory.Picture.ListenTo(desk.Subscribe);
        var (one, two) = (memory.Conversation(new("s", "one", null)), memory.Conversation(new("s", "two", null)));
        foreach (var state in (ObserveState[])[one, two])
        {
            await ComputerObserver.RunAsync(desk, state, new ObserveWindows(), Options, default);
            await ComputerObserver.RunAsync(desk, state, new ObserveTree("w1"), Options, default);
        }
        desk.Values["n3"] = "Q4 report";

        async Task<ObserveResult> Changes(ObserveState state) => await ComputerObserver.RunAsync(desk, state, new ObserveTree("w1") { Changes = true }, Options, default);
        (await Changes(one)).Tree!.Changes!.Changed.Should().NotBeEmpty();
        (await Changes(two)).Tree!.Changes!.Changed.Should().NotBeEmpty("the first one's read is not the second one's");
        (await Changes(one)).Tree!.Changes!.Changed.Should().BeEmpty();
    }

    [Fact]
    public async Task What_changes_in_every_note_is_left_out_until_it_stops()
    {
        var (desk, state, _) = await StartAsync();
        var told = new List<string?>();
        for (var i = 0; i < EventInfo.NoteRepeats + 2; i++)
        {
            await LaterAsync();
            desk.Values["n3"] = $"12:00:0{i}";
            desk.Stir();
            told.Add(await Note(desk, state));
        }

        told.Take(EventInfo.NoteRepeats).Should().OnlyContain(n => n != null && n.Contains("12:00:0"));
        told.Skip(EventInfo.NoteRepeats).Should().OnlyContain(n => n == null);
    }

    [Fact]
    public async Task A_note_keeps_its_budget()
    {
        var (desk, state, _) = await StartAsync();
        await LaterAsync();
        lock (desk.Nodes)
            for (var i = 0; i < 60; i++) desk.Nodes.Add(ActRunnerTests.Desk.Node(4 + i, 0, 1, Role.Text, $"Row {i} " + new string('x', 60)));
        desk.Stir();

        var note = await Note(desk, state);

        note!.Length.Should().BeLessThan(EventInfo.NoteMaxChars + 150);
        note.Split('\n').Length.Should().BeLessThanOrEqualTo(EventInfo.NoteMaxLines + 2);
        note.Should().Contain("more changes not shown");
    }

    [Fact]
    public async Task A_window_that_came_and_went_while_the_model_was_thinking_is_told()
    {
        var (desk, state, _) = await StartAsync();
        await using var watch = DesktopWatch.Start(desk, state, DesktopAwareness.Windows, Options);
        desk.OpenInFront();
        for (var i = 0; i < 100 && watch.Sights.All(s => s.Said is null); i++) await Task.Delay(20);
        desk.CloseOther();
        desk.ToFront(false);
        await watch.StopAsync();

        (await Note(desk, state, DesktopAwareness.Windows, watch)).Should().Contain("* \"Export PDF\" (Editor) opened and closed again; it said \"Format: PDF\"");
    }

    [Fact]
    public async Task A_change_seen_while_the_model_was_thinking_is_not_read_again()
    {
        var (desk, state, _) = await StartAsync();
        await LaterAsync();
        await using var watch = DesktopWatch.Start(desk, state, DesktopAwareness.Full, Options);
        desk.Values["n3"] = "Q4 report";
        desk.Stir();
        for (var i = 0; i < 150 && watch.Ready(ActRunnerTests.Desk.Main) is null; i++) await Task.Delay(20);
        await watch.StopAsync();
        var read = desk.TreesRead;
        await LaterAsync();

        (await Note(desk, state, watch: watch)).Should().Contain("Q4 report");
        desk.TreesRead.Should().Be(read);
    }

    [Fact]
    public async Task Where_the_keyboard_went_is_told_once()
    {
        var (desk, state, host) = await StartAsync(d => d.Carets = [4]);
        await ActRunnerTests.Run(host, null, "w1", new ActFocus { Target = "e3" });
        state.Told.Now.Should().StartWith("focus e3 ", "the action's answer said it");
        (await Note(desk, state))?.Should().NotContain("= now");

        desk.Focus = desk.Nodes.First(n => n.Identity.NativeId == "n2");
        (await Note(desk, state)).Should().Contain("= now focus e2 button");
        (await Note(desk, state))?.Should().NotContain("= now");
    }

    [Fact]
    public async Task The_feed_knows_whose_change_it_was_and_what_was_said()
    {
        var feed = new ChangeFeed();
        feed.Publish(new ChangeSignal(EventKind.PropertyChanged, 7, "a", DateTimeOffset.UtcNow));
        feed.LastFrom(7).Should().NotBeNull();
        feed.LastFrom(8).Should().BeNull("it was never heard, which proves nothing");
        var before = feed.LastFrom(7);
        await Task.Delay(20);
        feed.Publish(new ChangeSignal(EventKind.StructureChanged, null, "any", DateTimeOffset.UtcNow));
        feed.LastFrom(7).Should().BeAfter(before!.Value, "a change of no known app may be this one's");
        for (var i = 0; i <= EventInfo.AnnouncementsKept; i++) feed.Publish(new ChangeSignal(EventKind.Announcement, 7, "say", DateTimeOffset.UtcNow) { Text = $"{i}" });
        feed.SaidSince(DateTimeOffset.MinValue).Should().HaveCount(EventInfo.AnnouncementsKept);
    }
}
