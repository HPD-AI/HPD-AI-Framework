using HPD.TUI.Components;
using HPD.TUI.Controllers;
using HPD.TUI.Core;
using HPD.TUI.Layout;
using HPD.TUI.Rendering;

namespace HPD.TUI.Tests;

public sealed class FocusOrderTests
{
    [Fact]
    public void MoveNextAndPrevious_FollowTheOrderAndWrap()
    {
        var (a, b, c) = (new Probe(), new Probe(), new Probe());
        var focus = new FocusManager();
        focus.SetOrder(a, b, c);

        Assert.True(focus.MoveNext());
        Assert.Same(a, focus.Focused);
        focus.MoveNext();
        focus.MoveNext();
        Assert.Same(c, focus.Focused);
        focus.MoveNext();
        Assert.Same(a, focus.Focused);
        focus.MovePrevious();
        Assert.Same(c, focus.Focused);
        Assert.True(c.IsFocused);
        Assert.False(a.IsFocused);
    }

    [Fact]
    public void Move_SkipsHiddenComponents_AndComponentsUnderAHiddenParent()
    {
        var (a, b, c) = (new Probe(), new Probe(), new Probe());
        var parent = new Container();
        parent.Add(c);
        parent.IsVisible = false;
        b.IsVisible = false;
        var focus = new FocusManager();
        focus.SetOrder(a, b, c);
        focus.SetFocus(a);

        focus.MoveNext();

        Assert.Same(a, focus.Focused);
    }

    [Fact]
    public void Move_SkipsAComponentBelowItsBreakpoint()
    {
        var (a, b) = (new Probe(), new Probe());
        var side = new Breakpoint(b, hideBelow: 50);
        var root = new Stack(Orientation.Horizontal).Add(a).Add(side);
        TuiCapture.RenderToString(root, 30, 1);
        var focus = new FocusManager();
        focus.SetOrder(a, b);
        focus.SetFocus(a);

        focus.MoveNext();

        Assert.Same(a, focus.Focused);
    }

    [Fact]
    public void PushedScope_HasNoOrder_AndPopRestoresTheOrder()
    {
        var (a, b, dialog) = (new Probe(), new Probe(), new Probe());
        var focus = new FocusManager();
        focus.SetOrder(a, b);
        focus.SetFocus(a);

        focus.PushFocus(dialog);
        Assert.False(focus.MoveNext());
        Assert.Same(dialog, focus.Focused);

        focus.PopFocus();
        Assert.Same(a, focus.Focused);
        focus.MoveNext();
        Assert.Same(b, focus.Focused);
    }

    [Fact]
    public void HidingTheFocusedComponent_MovesFocusOnTheNextInput()
    {
        var (a, b) = (new Probe(), new Probe());
        var focus = new FocusManager();
        focus.SetOrder(a, b);
        focus.SetFocus(a);

        a.IsVisible = false;
        focus.HandleInput(new KeyEvent(KeyCode.Enter));

        Assert.Same(b, focus.Focused);
        Assert.Equal(0, a.Inputs);
        Assert.Equal(1, b.Inputs);
    }

    private sealed class Probe : Component, IFocusable
    {
        public bool IsFocused { get; set; }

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
