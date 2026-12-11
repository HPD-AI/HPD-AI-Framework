using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Layout;
using HPD.TUI.Rendering;

namespace HPD.TUI.Tests;

public sealed class VisibilityTests
{
    private static string[] Lines(IComponent component, int width, int height) =>
        TuiCapture.RenderToString(component, width, height)
            .Split('\n')
            .Select(static line => line.TrimEnd())
            .ToArray();

    [Fact]
    public void VerticalStack_LeavesNoLineForAHiddenChild()
    {
        var middle = new Text("b");
        var stack = new Stack().Add(new Text("a")).Add(middle).Add(new Text("c"));

        middle.IsVisible = false;

        Assert.Equal(["a", "c"], Lines(stack, 10, 2));
    }

    [Fact]
    public void HorizontalStack_LeavesNoGapForAHiddenChild()
    {
        var middle = new Text("b");
        var stack = new Stack(Orientation.Horizontal) { Gap = 1 }.Add(new Text("a")).Add(middle).Add(new Text("c"));

        middle.IsVisible = false;

        Assert.Equal("a c", Lines(stack, 10, 1)[0]);
    }

    [Fact]
    public void HiddenChild_ShowsAgainInPlace()
    {
        var middle = new Text("b") { IsVisible = false };
        var container = new Container();
        container.Add(new Text("a"));
        container.Add(middle);
        container.Add(new Text("c"));

        middle.IsVisible = true;

        Assert.Equal(["a", "b", "c"], Lines(container, 10, 3));
    }

    [Fact]
    public void HidingAComponent_InvalidatesItsLayout()
    {
        var text = new Text("a");
        var layout = text.LayoutRevision;

        text.IsVisible = false;

        Assert.NotEqual(layout, text.LayoutRevision);
    }

    [Fact]
    public void GridColumn_HideBelow_DropsTheColumnAndItsGap()
    {
        var grid = new Grid { ColumnGap = 1 }
            .AddColumn(new GridColumn(SizePolicy.Content()) { HideBelow = 20 })
            .AddColumn(SizePolicy.Fill())
            .AddRow(new Text("side"), new Text("main"));

        Assert.Equal("side main", Lines(grid, 30, 1)[0]);
        Assert.Equal("main", Lines(grid, 15, 1)[0]);
    }

    [Fact]
    public void GridColumn_WithEveryCellHidden_TakesNoWidth()
    {
        var side = new Text("side") { IsVisible = false };
        var grid = new Grid { ColumnGap = 1 }
            .AddColumn(SizePolicy.Fixed(6))
            .AddColumn(SizePolicy.Fill())
            .AddRow(side, new Text("main"));

        Assert.Equal("main", Lines(grid, 30, 1)[0]);
    }

    [Fact]
    public void Breakpoint_HidesItsChildBelowTheWidth()
    {
        var stack = new Stack(Orientation.Horizontal) { Gap = 1 }
            .Add(new Breakpoint(new Text("side"), hideBelow: 20))
            .Add(new Text("main"));

        Assert.Equal("side main", Lines(stack, 30, 1)[0]);
        Assert.Equal("main", Lines(stack, 15, 1)[0]);
    }

    [Fact]
    public void HiddenChild_TakesNoInput()
    {
        var hidden = new InputProbe { IsVisible = false };
        var container = new Container();
        container.Add(hidden);

        Assert.False(container.HandleInput(new KeyEvent(KeyCode.Enter)));
        Assert.Equal(0, hidden.Inputs);
    }

    private sealed class InputProbe : Component
    {
        public int Inputs { get; private set; }

        public override Measurement Measure(in RenderContext context, LayoutConstraints constraints) => new(1, 1);

        public override void Render(in RenderContext context, ref DisplayListBuilder output) => output.Write("x", context.Theme.Text);

        public override bool HandleInput(in TuiInputEvent input)
        {
            Inputs++;
            return true;
        }
    }
}
