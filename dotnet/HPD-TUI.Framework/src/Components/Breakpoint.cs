using HPD.TUI.Core;
using HPD.TUI.Layout;

namespace HPD.TUI.Components;

/// <summary>Which width a <see cref="Breakpoint"/> compares with its threshold.</summary>
public enum BreakpointWidth
{
    /// <summary>The terminal width (<see cref="RenderContext.ViewportWidth"/>), wherever the breakpoint is placed.</summary>
    Terminal,

    /// <summary>The width the breakpoint's parent gives it, such as a grid column or the rest of a horizontal stack.</summary>
    Available
}

/// <summary>
/// Shows its child only while a width is at least <see cref="HideBelow"/> columns. By default that is the terminal
/// width, the same width <see cref="GridColumn.HideBelow"/> uses, so the breakpoint works the same inside grid cells,
/// stacks and transcript entries. Below the threshold it measures 0×0, is not drawn and takes no input. It follows
/// resizes without app code.
/// </summary>
/// <remarks>
/// With <see cref="BreakpointWidth.Terminal"/> layouts leave no gap for a hidden breakpoint. With
/// <see cref="BreakpointWidth.Available"/> the width is known only once the parent lays it out, so a hidden
/// breakpoint is still placed and takes no rows or columns, but a grid or horizontal stack may keep the gap next to it.
/// </remarks>
public sealed class Breakpoint : Component
{
    private int _lastWidth = int.MaxValue;

    /// <summary>Wraps <paramref name="child"/>, hiding it below <paramref name="hideBelow"/> terminal columns.</summary>
    public Breakpoint(IComponent child, int hideBelow)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentOutOfRangeException.ThrowIfNegative(hideBelow);
        Child = child;
        HideBelow = hideBelow;
        AdoptChild(child);
    }

    /// <summary>The wrapped component.</summary>
    public IComponent Child { get; }

    /// <summary>The width, in columns, below which the child is hidden.</summary>
    public int HideBelow { get; }

    /// <summary>Which width is compared with <see cref="HideBelow"/>. Defaults to <see cref="BreakpointWidth.Terminal"/>.</summary>
    public BreakpointWidth Basis { get; init; } = BreakpointWidth.Terminal;

    /// <inheritdoc />
    public override ComponentDependencies Dependencies { get; } = new(
        RenderContextFields.Width | RenderContextFields.Height | RenderContextFields.Viewport,
        ComponentDependencies.Static.Paint | RenderContextFields.Viewport);

    internal override bool IsShown(in RenderContext context)
    {
        if (!IsVisible) return false;
        if (Basis == BreakpointWidth.Available) return true;
        _lastWidth = context.ViewportWidth;
        return _lastWidth >= HideBelow;
    }

    // Input follows the width last laid out; before the first layout the child is treated as shown.
    internal override bool AcceptsInput => IsVisible && _lastWidth >= HideBelow;

    /// <inheritdoc />
    public override Measurement Measure(in RenderContext context, LayoutConstraints constraints)
    {
        if (!ShownAt(constraints.MaxWidth)) return new Measurement(0, 0, 0);
        return MeasureChild(Child, in context, constraints);
    }

    /// <inheritdoc />
    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        if (!ShownAt(output.MaxWidth)) return;
        output.Render(Child, in context, output.MaxWidth);
    }

    /// <inheritdoc />
    public override bool HandleInput(in TuiInputEvent input) =>
        AcceptsInput && ChildAcceptsInput(Child) && Child.HandleInput(in input);

    private bool ShownAt(int availableWidth)
    {
        if (Basis != BreakpointWidth.Available) return true;
        _lastWidth = availableWidth;
        return availableWidth >= HideBelow;
    }
}
