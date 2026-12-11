using HPD.TUI.Components;
using HPD.TUI.Controllers;
using HPD.TUI.Core;
using HPD.TUI.Flows;
using HPD.TUI.Layout;
using HPD.TUI.Rendering;
using HPD.TUI.Terminal;
using HPD.TUI.Transcript;

namespace HPD.TUI.Tests;

// Gaps found by the agent TUI sample app: breakpoints in grid cells, grids in notices, shrinking grid columns, stack
// heights, empty inline dialogs, Ctrl+letter keys and transcript scrolling keys.
public sealed class LayoutRegressionTests
{
    [Fact]
    public void Breakpoint_InsideGridCell_ComparesTerminalWidthNotColumnWidth()
    {
        var grid = new Grid()
            .AddColumn(SizePolicy.Content())
            .AddColumn(SizePolicy.Fill())
            .AddRow(new Stack().Add(new Breakpoint(new Text("shown"), 30)), new Text("x"));

        Assert.Contains("shown", TuiCapture.RenderToString(grid, 80, 2), StringComparison.Ordinal);
        Assert.DoesNotContain("shown", TuiCapture.RenderToString(grid, 20, 2), StringComparison.Ordinal);
    }

    [Fact]
    public void GridColumnHideBelow_InNestedGrid_ComparesTerminalWidth()
    {
        var inner = new Grid()
            .AddColumn(SizePolicy.Content())
            .AddColumn(new GridColumn(SizePolicy.Content()) { HideBelow = 50 })
            .AddRow(new Text("a"), new Text("wide-only"));
        var outer = new Grid()
            .AddColumn(SizePolicy.Fixed(20))
            .AddRow(inner);

        Assert.Contains("wide-only", TuiCapture.RenderToString(outer, 80, 2), StringComparison.Ordinal);
        Assert.DoesNotContain("wide-only", TuiCapture.RenderToString(outer, 40, 2), StringComparison.Ordinal);
    }

    [Fact]
    public void NoticeCell_WithGridBody_RendersTheGrid()
    {
        var body = new Grid()
            .AddColumn(SizePolicy.Content())
            .AddColumn(SizePolicy.Fill())
            .AddRow(new Text("name"), new Text("value"))
            .AddRow(new Text("other"), new Text("second"));
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("n", new NoticeCell("Title", body), Spacing: 0));
        var view = new TranscriptView(model, new TranscriptRenderers(), new TranscriptViewOptions { Height = 5 });

        var lines = TuiCapture.RenderToLines(view, 40, 5, trimTrailingBlankLines: true).Select(static l => l.TrimEnd());

        Assert.Equal(["• Title", "  name  value", "  other second"], lines);
    }

    [Fact]
    public void Prefix_WritesPrefixOnEveryRowOfAGrid()
    {
        var grid = new Grid()
            .AddColumn(SizePolicy.Content())
            .AddRow(new Text("one"))
            .AddRow(new Text("two"));

        var lines = TuiCapture.RenderToLines(TranscriptRendering.Prefix(grid, "│ ", "│ "), 20, 3, trimTrailingBlankLines: true)
            .Select(static l => l.TrimEnd());

        Assert.Equal(["│ one", "│ two"], lines);
    }

    [Fact]
    public void NoticeCell_WithHorizontalStack_WrapsInsideTheSecondColumn()
    {
        var body = new Stack(Orientation.Horizontal)
            .Add(new Text("key: "))
            .Add(new Text("aaaa bbbb cccc dddd"));
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("n", new NoticeCell("Title", body), Spacing: 0));
        var view = new TranscriptView(model, new TranscriptRenderers(), new TranscriptViewOptions { Height = 6 });

        var lines = TuiCapture.RenderToLines(view, 18, 6, trimTrailingBlankLines: true).Select(static l => l.TrimEnd());

        Assert.Equal(["• Title", "  key: aaaa bbbb c", "       ccc dddd"], lines);
    }

    [Fact]
    public void Stack_HorizontalChildThatWraps_KeepsLaterLinesInItsColumn()
    {
        var stack = new Stack()
            .Add(new Stack(Orientation.Horizontal).Add(new Text("> ")).Add(new Text("abcdefgh")))
            .Add(new Text("next"));

        var lines = TuiCapture.RenderToLines(stack, 6, 5, trimTrailingBlankLines: true).Select(static l => l.TrimEnd());

        Assert.Equal(["> abcd", "  efgh", "next"], lines);
    }

    [Fact]
    public void Text_MeasureOfWrappedText_ReportsItsWidestLine()
    {
        var text = new Text("aaaa bbbb cccc dddd");
        var context = new RenderContext(40, 10, Theme.Default);

        var measured = text.Measure(in context, LayoutConstraints.Loose(11, 10));

        Assert.Equal(11, measured.MaxWidth);
        Assert.Equal(2, measured.Height);
    }

    [Fact]
    public void Grid_ContentColumnsThatDoNotFit_ShrinkAndTruncateOnOneRow()
    {
        var grid = new Grid { ColumnGap = 1 }
            .AddColumn(SizePolicy.Content())
            .AddColumn(SizePolicy.Content())
            .AddColumn(SizePolicy.Fixed(3))
            .AddRow(new Text("aaaaaaaaaaaaaaaaaaaa"), new Text("bbbbbbbbbb"), new Text("end"));

        var lines = TuiCapture.RenderToLines(grid, 20, 3, trimTrailingBlankLines: true);

        var line = Assert.Single(lines);
        Assert.EndsWith(" end", line, StringComparison.Ordinal);
        Assert.Equal(2, line.Count(static c => c == '…'));
        // 15 columns are left for the two Content columns (20 wide and 10 wide); they shrink in proportion.
        Assert.Equal("aaaaaaaaa… bbbb… end", line);
    }

    [Fact]
    public void Grid_ContentColumnsThatFit_AreNotShrunk()
    {
        var grid = new Grid { ColumnGap = 1 }
            .AddColumn(SizePolicy.Content())
            .AddColumn(SizePolicy.Fill())
            .AddColumn(SizePolicy.Content())
            .AddRow(new Text("left"), new Text("mid"), new Text("right"));

        Assert.Equal("left mid       right", TuiCapture.RenderToLines(grid, 20, 1)[0]);
    }

    [Fact]
    public void Stack_VerticalMeasure_MatchesRenderedRows()
    {
        var stack = new Stack().Add(new Text("a")).Add(new Text("b")).Add(new Text("c"));
        var gapped = new Stack { Gap = 1 }.Add(new Text("a")).Add(new Text("b\nc"));
        var context = new RenderContext(40, 20, Theme.Default);

        Assert.Equal(3, stack.Measure(in context, LayoutConstraints.Loose(40, 20)).Height);
        Assert.Equal(4, gapped.Measure(in context, LayoutConstraints.Loose(40, 20)).Height);
        Assert.Equal(["a", "", "b", "c"], TuiCapture.RenderToLines(gapped, 10, 6, trimTrailingBlankLines: true).Select(static l => l.TrimEnd()));
    }

    [Fact]
    public void InlineDialogs_WhenEmpty_TakesNoRowInAStack()
    {
        var host = new DialogHost(new Text("content"), new FocusManager());
        var dialogs = new DialogService(host, new DialogServiceOptions { Presentation = DialogPresentation.Inline });
        var stack = new Stack().Add(new Text("above")).Add(dialogs.InlineDialogs).Add(new Text("below"));
        var context = new RenderContext(40, 10, Theme.Default);

        Assert.Equal(["above", "below"], TuiCapture.RenderToLines(stack, 40, 4, trimTrailingBlankLines: true).Select(static l => l.TrimEnd()));
        Assert.Equal(2, stack.Measure(in context, LayoutConstraints.Loose(40, 10)).Height);
    }

    [Fact]
    public void KeyParser_ControlCharacter_IsCtrlLetter()
    {
        Assert.Equal(new KeyEvent(KeyCode.Character, new Rune('c'), KeyModifiers.Ctrl), KeyParser.Parse("\x03"));
        Assert.Equal(new KeyEvent(KeyCode.Character, new Rune('a'), KeyModifiers.Ctrl), KeyParser.Parse("\x01"));
        Assert.Equal(KeyCode.Enter, KeyParser.Parse("\r").Key);
        Assert.Equal(KeyCode.Tab, KeyParser.Parse("\t").Key);
    }

    [Fact]
    public void ConsoleKeyMapper_CtrlC_IsCtrlLetterNotUnknown()
    {
        var mapped = ConsoleKeyMapper.Map(new ConsoleKeyInfo('\x03', ConsoleKey.C, shift: false, alt: false, control: true));
        var other = ConsoleKeyMapper.Map(new ConsoleKeyInfo('\x0c', ConsoleKey.L, shift: false, alt: false, control: true));

        Assert.Equal(new KeyEvent(KeyCode.Character, new Rune('c'), KeyModifiers.Ctrl), mapped);
        Assert.Equal(new KeyEvent(KeyCode.Character, new Rune('l'), KeyModifiers.Ctrl), other);
    }

    [Fact]
    public void TranscriptView_Focused_ScrollsWithLineAndHomeEndKeys()
    {
        var model = new TranscriptModel();
        for (var i = 0; i < 10; i++) model.Add(new TranscriptEntry($"e{i}", new TextCell($"row {i}"), Spacing: 0));
        var view = new TranscriptView(model, new TranscriptRenderers(), new TranscriptViewOptions { Height = 3 });
        var focus = new FocusManager();
        string Top() => TuiCapture.RenderToLines(view, 20, 3)[0].TrimEnd();
        Assert.Equal("row 7", Top());

        focus.SetFocus(view);
        Assert.True(focus.HandleInput(new KeyEvent(KeyCode.UpArrow)));
        Assert.Equal("row 6", Top());
        Assert.True(focus.HandleInput(new KeyEvent(KeyCode.Home)));
        Assert.Equal("row 0", Top());
        Assert.True(focus.HandleInput(new KeyEvent(KeyCode.DownArrow)));
        Assert.Equal("row 1", Top());
        Assert.True(focus.HandleInput(new KeyEvent(KeyCode.End)));
        Assert.Equal("row 7", Top());
        Assert.False(focus.HandleInput(new KeyEvent(KeyCode.Character, new Rune('x'))));
        Assert.False(focus.HandleInput(new KeyEvent(KeyCode.UpArrow, Modifiers: KeyModifiers.Ctrl)));
    }

    [Fact]
    public void TranscriptView_NotFocused_LeavesLineKeysToOthers()
    {
        var model = new TranscriptModel();
        for (var i = 0; i < 10; i++) model.Add(new TranscriptEntry($"e{i}", new TextCell($"row {i}"), Spacing: 0));
        var view = new TranscriptView(model, new TranscriptRenderers(), new TranscriptViewOptions { Height = 3 });
        _ = TuiCapture.RenderToString(view, 20, 3);

        Assert.False(view.HandleInput(new KeyEvent(KeyCode.UpArrow)));
        Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageUp)));
    }
}
