using HPD.TUI.Core;

namespace HPD.TUI.Components;

/// <summary>
/// Shows its child only while the terminal is at least <see cref="HideBelow"/> columns wide. Below that it measures
/// 0×0, is not drawn and takes no input; layouts leave no gap for it. It follows resizes without app code.
/// </summary>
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

    /// <summary>The terminal width, in columns, below which the child is hidden.</summary>
    public int HideBelow { get; }

    /// <inheritdoc />
    public override ComponentDependencies Dependencies => ComponentDependencies.Static;

    internal override bool IsShown(in RenderContext context)
    {
        _lastWidth = context.Width;
        return IsVisible && context.Width >= HideBelow;
    }

    // Input follows the width last laid out; before the first layout the child is treated as shown.
    internal override bool AcceptsInput => IsVisible && _lastWidth >= HideBelow;

    /// <inheritdoc />
    public override Measurement Measure(in RenderContext context, Layout.LayoutConstraints constraints) =>
        MeasureChild(Child, in context, constraints);

    /// <inheritdoc />
    public override void Render(in RenderContext context, ref DisplayListBuilder output) =>
        output.Render(Child, in context, output.MaxWidth);

    /// <inheritdoc />
    public override bool HandleInput(in TuiInputEvent input) =>
        AcceptsInput && ChildAcceptsInput(Child) && Child.HandleInput(in input);
}
