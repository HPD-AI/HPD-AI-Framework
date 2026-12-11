using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Rendering;
using HPD.TUI.Terminal;

namespace HPD.TUI.Tests;

public sealed class CenteredOverlayTests
{
    private static string[] Lines(Overlay overlay, int width, int height) =>
        TuiCapture.RenderToString(overlay, width, height).Split('\n');

    [Fact]
    public void Centered_PlacesTheChildInTheMiddle_AndFollowsTheTerminalSize()
    {
        var overlay = Overlay.Centered(new Text("hello"), maxWidth: 80);

        var narrow = Lines(overlay, 21, 5);
        Assert.Equal(8, narrow[2].IndexOf("hello", StringComparison.Ordinal));
        Assert.DoesNotContain("hello", narrow[1]);

        var wide = Lines(overlay, 41, 5);
        Assert.Equal(18, wide[2].IndexOf("hello", StringComparison.Ordinal));
    }

    [Fact]
    public void Centered_IsCappedByMaxWidth()
    {
        var overlay = Overlay.Centered(new Text("abcdefghij"), maxWidth: 4);

        var lines = Lines(overlay, 20, 3);

        Assert.Equal(8, lines[0].IndexOf("abcd", StringComparison.Ordinal));
        Assert.Equal(8, lines[1].IndexOf("efgh", StringComparison.Ordinal));
        Assert.All(lines, static line => Assert.True(line.TrimEnd().Length <= 12));
    }

    [Fact]
    public void AbsoluteOverlay_IsUnchanged()
    {
        var overlay = new Overlay(new Text("hi"), x: 3, y: 1, width: 10);

        var lines = Lines(overlay, 20, 3);

        Assert.Equal(3, lines[1].IndexOf("hi", StringComparison.Ordinal));
    }

    [Fact]
    public void Centered_KeepsEveryLineAtItsColumn_ThroughTheRetainedDisplayList()
    {
        var overlay = Overlay.Centered(new Text("abcdefghij"), maxWidth: 4);
        var context = new RenderContext(20, 5, Theme.Default);
        using var list = new RetainedDisplayList();
        using var grid = new TerminalGrid(20, 5);

        list.Prepare(overlay, in context, 20);
        list.Replay(grid);
        list.Prepare(overlay, in context, 20);
        grid.Clear();
        list.Replay(grid);

        var lines = Enumerable.Range(0, 5).Select(row => RowText(grid, row)).ToArray();
        Assert.Equal(8, lines[1].IndexOf("abcd", StringComparison.Ordinal));
        Assert.Equal(8, lines[2].IndexOf("efgh", StringComparison.Ordinal));
        Assert.Equal(8, lines[3].IndexOf("ij", StringComparison.Ordinal));
    }

    private static string RowText(TerminalGrid grid, int row)
    {
        var builder = new System.Text.StringBuilder();
        for (var x = 0; x < grid.Width; x++)
        {
            var cell = grid.GetCell(x, row);
            if (cell.IsContinuation) continue;
            builder.Append(grid.GetGrapheme(cell));
        }

        return builder.ToString();
    }
}
