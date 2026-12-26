using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using static HPD.Agent.ToolHarness.Computer.Tests.ActRunnerTests;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Answers that show the desktop by themselves: ranked by what the action did, the window before in short, a picture when text is not enough.</summary>
public class AutomaticViewTests
{
    /// <summary>A toolbar, a page with paragraphs, and a list of files beside them.</summary>
    private static void Office(Desk d)
    {
        d.Nodes.Clear();
        d.Nodes.Add(Desk.Node(0, null, 0, Role.Window, "Report - Editor"));
        d.Nodes.Add(Desk.Node(1, 0, 1, Role.Toolbar, "Standard"));
        for (var i = 2; i < 14; i++) d.Nodes.Add(Desk.Node(i, 1, 2, Role.Button, $"Tool {i}"));
        d.Nodes.Add(Desk.Node(14, 0, 1, Role.Document, "Page"));
        for (var i = 15; i < 55; i++) d.Nodes.Add(Desk.Node(i, 14, 2, Role.TextBox, $"Paragraph {i}"));
        d.Nodes.Add(Desk.Node(55, 0, 1, Role.List, "Files"));
        for (var i = 56; i < 96; i++) d.Nodes.Add(Desk.Node(i, 55, 2, Role.ListItem, $"File {i}"));
    }

    private static async Task<(Desk Desk, ActHost Host)> AutomaticAsync(Action<Desk>? setup = null)
    {
        var (desk, host) = await StartAsync(setup, s => s with { View = new ViewSettings(true, new OfferedTools(true, false, false)), Observe = s.Observe with { Automatic = true } });
        return (desk, host);
    }

    private static string Ref(ActHost host, Desk desk, int node) => host.Observed.Refs.Element(desk.Nodes[node].Identity);

    [Fact]
    public async Task Without_the_setting_an_answer_has_no_view()
    {
        var (desk, host) = await StartAsync(Office);
        var result = await Run(host, null, "w1", new ActPress { Target = Ref(host, desk, 2) });
        (result.View, result.Screenshot, result.Picture).Should().Be((null, null, null));
        System.Text.Json.JsonSerializer.Serialize(result, ComputerToolHarnessJsonContext.Default.ActResult).Should().NotContain("\"view\"").And.NotContain("\"screenshot\"");
    }

    [Fact]
    public async Task The_first_answer_has_all_of_the_window_and_the_next_what_was_worked_on_in_full_and_the_rest_in_a_line()
    {
        var (desk, host) = await AutomaticAsync(Office);
        var first = await Run(host, null, "w1", new ActPress { Target = Ref(host, desk, 2) });
        first.View.Should().Contain("Tool 3").And.Contain("Paragraph 15").And.Contain("File 56").And.NotContain("Observe").And.NotContain("[tree");
        first.Next.Should().BeNull();

        var second = await Run(host, null, "w1", new ActPress { Target = Ref(host, desk, 30) });
        for (var i = 15; i < 55; i++) second.View.Should().Contain($"\"Paragraph {i}\"", "the page worked in is shown in full");
        second.View.Should().Contain("\"Files\"").And.Contain("(40 inside: File 56");
        second.View.Should().NotContain("\"File 80\"");
        second.View.Should().Contain("\"Tool 2\"", "it was worked on just before").And.Contain("(11 more inside: Tool 3");

        // It goes to the list: now that is in full, and the page is short.
        var third = await Run(host, null, "w1", new ActPress { Target = Ref(host, desk, 60) });
        third.View.Should().Contain("\"File 80\"").And.Contain("\"Paragraph 30\"").And.NotContain("\"Paragraph 40\"");
    }

    [Fact]
    public async Task A_window_worked_in_before_stays_in_short_with_refs_that_work()
    {
        var (desk, host) = await AutomaticAsync(Office);
        var file = Ref(host, desk, 60);
        await Run(host, null, "w1", new ActPress { Target = file });
        desk.OnPerform = desk.OpenInFront;
        desk.SignalOnPerform = true;
        var result = await Run(host, null, "w1", new ActPress { Target = file });
        result.Windows!.Opened.Should().ContainSingle();
        result.View.Should().Contain("w1 \"Report - Editor\" (worked in before").And.Contain(file).And.Contain("\"Files\"").And.Contain("\"Page\"").And.NotContain("Paragraph 40");
        result.View!.Length.Should().BeLessThan(ProjectionRules.ViewMaxChars);

        desk.OnPerform = null;
        (await Run(host, null, "w1", new ActPress { Target = file })).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task An_app_that_stops_answering_is_said_in_every_answer_until_it_answers()
    {
        var (desk, host) = await AutomaticAsync(Office);
        var tool = Ref(host, desk, 2);
        (await Run(host, null, "w1", new ActPress { Target = tool })).Windows!.NotAnswering.Should().BeNull();

        desk.Hung = true;
        for (var i = 0; i < 2; i++)
        {
            var hung = await Run(host, null, "w1", new ActPress { Target = tool });
            hung.Windows!.NotAnswering.Should().StartWith("w1: the app has stopped answering").And.Contain("stays saved");
            hung.View.Should().Contain("w1 \"Report - Editor\" cannot be read").And.NotContain("as last shown").And.NotContain("Tool 3");
        }

        desk.Hung = false;
        var back = await Run(host, null, "w1", new ActPress { Target = tool });
        back.Windows!.NotAnswering.Should().BeNull();
        back.View.Should().NotContain("cannot be read");
    }

    [Fact]
    public async Task An_app_that_stops_answering_is_said_without_the_view_too()
    {
        var (desk, host) = await StartAsync(Office);
        desk.Hung = true;
        (await Run(host, null, "w1", new ActPress { Target = Ref(host, desk, 2) })).Windows!.NotAnswering.Should().StartWith("w1: ");
    }

    [Fact]
    public async Task An_empty_desktop_is_said_outright()
    {
        var (desk, host) = await AutomaticAsync();
        desk.Empty = true;
        (await AutomaticView.OpenAsync(desk, null, host.Observed, OpeningView.Both, host.Settings.Observe, default)).Text.Should().StartWith("No window is open");
        var result = await Run(host, null, null, new ActKeys { Keys = "escape" });
        result.Ok.Should().BeFalse();
        result.View.Should().StartWith("No window is open");
    }

    [Fact]
    public async Task The_model_gets_the_view_as_text_beside_the_result()
    {
        var (desk, host) = await AutomaticAsync(Office);
        var result = await Run(host, null, "w1", new ActPress { Target = Ref(host, desk, 2) });
        var parts = await ComputerView.ContentAsync(result with { Picture = new CaptureResult { Ok = false } }, image => new(image));
        var text = parts.Should().ContainSingle().Which.Should().BeOfType<Microsoft.Extensions.AI.TextContent>().Subject.Text;
        text.Should().StartWith("{\"ok\":true").And.Contain($"\n{result.View}").And.NotContain("\\u00").And.NotContain("\"view\"");
    }

    [Fact]
    public async Task A_batch_that_was_refused_is_answered_with_the_view_and_no_advice_to_look()
    {
        var (_, host) = await AutomaticAsync(Office);
        var result = await Run(host, null, "w1", new ActPress { Target = "e999999" });
        result.Ok.Should().BeFalse();
        result.View.Should().Contain("Report - Editor");
        $"{result.Error!.Message} {result.Error.Hint}".Should().NotContain("Observe");
    }

    [Theory]
    [InlineData("Observe again for a current ref.", null)]
    [InlineData("Use a ref from Observe tree or find, e.g. \"e12\".", null)]
    [InlineData("The option does not read as selected; observe before retrying.", "The option does not read as selected; see the view before retrying.")]
    [InlineData("The table could not be found again (gone). Observe again.", "The table could not be found again (gone).")]
    [InlineData("Nothing sent. Capture the window and use a point in that, or give Act the window the point is in.", "Nothing sent. Give Act the window the point is in.")]
    [InlineData("It could do it twice: see now, or read the element. ", "It could do it twice: see now and the view. ")]
    [InlineData("The value was observed.", "The value was observed.")]
    public void Advice_to_call_a_tool_that_is_not_there_is_left_out(string said, string? left) => AutomaticView.WithoutAbsent(said, new OfferedTools(true, false, false)).Should().Be(left);

    [Fact]
    public void Advice_and_the_guide_name_the_tools_that_were_added()
    {
        const string Look = "Observe again for a current ref.", Shoot = "Nothing sent. Capture the window and use a point in that.";
        OfferedTools observe = new(true, true, false), capture = new(true, false, true);
        AutomaticView.WithoutAbsent(Look, observe).Should().Be(Look);
        AutomaticView.WithoutAbsent(Shoot, observe).Should().Be("Nothing sent.");
        AutomaticView.WithoutAbsent(Look, capture).Should().BeNull();
        AutomaticView.WithoutAbsent(Shoot, capture).Should().Be(Shoot);
        AutomaticView.Guide(new(true, false, false)).Should().Contain("no separate tool for looking").And.NotContain("Observe").And.NotContain("Capture");
        AutomaticView.Guide(observe).Should().Contain("Observe reads").And.NotContain("no separate tool").And.NotContain("Capture");
        AutomaticView.Guide(capture).Should().Contain("no separate tool for reading").And.Contain("Capture takes").And.NotContain("Observe");
    }

    [Fact]
    public void A_picture_comes_when_text_does_not_say_what_changed()
    {
        var bounds = new Rect(0, 0, 1000, 1000);
        CapturedImage Shot(int tiles, double x = 0) => new("cap-1", "image/png", new byte[] { 1 }, 1000, 1000, bounds, 1, 1, true)
        { Changed = [.. Enumerable.Range(0, tiles).Select(i => new Rect(x + i % 10 * 32, i / 10 * 32, 32, 32))] };
        var none = new HashSet<ProjectionRules.PictureSign>();
        var canvas = new ObservedTree(Desk.Main, [Desk.Node(0, null, 0, Role.Window, "Image") with { Bounds = Evidence<Rect>.Known(bounds) },
            Desk.Node(1, 0, 1, Role.Unknown, "") with { Bounds = Evidence<Rect>.Known(new Rect(0, 0, 800, 800)) }], true, null);

        AutomaticView.NeedsPicture(none, Shot(ProjectionRules.PictureChangedTiles - 1), null, []).Should().BeFalse();
        AutomaticView.NeedsPicture(none, Shot(ProjectionRules.PictureChangedTiles), null, []).Should().BeTrue();
        AutomaticView.NeedsPicture(none, Shot(ProjectionRules.PictureChangedTiles), null, [new Rect(0, 0, 330, 330)]).Should().BeFalse("the answer tells that change");
        AutomaticView.NeedsPicture(none, Shot(ProjectionRules.PictureChangedTiles), null, [bounds]).Should().BeTrue("a change of the whole page tells nothing of what is different");
        AutomaticView.NeedsPicture(none, Shot(1), canvas, []).Should().BeTrue("a drawing has no text");
        AutomaticView.NeedsPicture(none, Shot(0), canvas, []).Should().BeFalse();
        AutomaticView.NeedsPicture(new HashSet<ProjectionRules.PictureSign> { ProjectionRules.PictureSign.Scroll }, Shot(0), null, []).Should().BeTrue();
        AutomaticView.NeedsPicture(new HashSet<ProjectionRules.PictureSign> { ProjectionRules.PictureSign.Scroll, ProjectionRules.PictureSign.WindowOpened }, Shot(90), null, []).Should().BeFalse("the new window is told in full");
    }

    [Fact]
    public void A_capture_says_what_changed_since_the_last_of_the_same_window()
    {
        var ledger = new CaptureLedger();
        var at = new Rect(100, 200, 128, 64);
        CapturedImage Take(byte[] pixels, WindowId window) => CaptureCore.Finish(ledger, (new RawFrame(64, 32, pixels), true), at, window, at).Image!;
        var one = Enumerable.Repeat((byte)90, 64 * 32 * 4).ToArray();
        var other = (byte[])one.Clone();
        other[(5 * 64 + 40) * 4] = 200;
        Take(one, Desk.Main).Changed.Should().BeNull("there is nothing to compare with");
        Take(one, Desk.Main).Changed.Should().BeEmpty();
        Take(other, Desk.Other).Changed.Should().BeNull();
        Take(other, Desk.Main).Changed.Should().Equal(new Rect(164, 200, 64, 64));
    }
}
