using HPD.TUI.Core;

namespace HPD.TUI.Layout;

/// <summary>Places children one below another, or side by side.</summary>
/// <remarks>
/// In a vertical stack a child that measures zero rows takes no row and no gap. One child can be the fill child
/// (<see cref="Add(IComponent, bool)"/>): it gets the rows the other children leave, down to the bottom of the screen.
/// In a horizontal stack each child starts on the stack's first row and a child that wraps keeps its later lines in
/// its own column.
/// </remarks>
public sealed class Stack : Component
{
    private readonly List<IComponent> _children = [];
    private IComponent? _fill;

    public Stack(Orientation orientation = Orientation.Vertical)
    {
        Orientation = orientation;
    }

    public Orientation Orientation { get; }

    public int Gap { get; init; }

    public IReadOnlyList<IComponent> Children => _children;

    /// <summary>The child that takes the remaining height of a vertical stack, or <see langword="null"/>.</summary>
    public IComponent? FillChild => _fill;

    public override ComponentDependencies Dependencies => ComponentDependencies.Static;

    public Stack Add(IComponent child)
    {
        ArgumentNullException.ThrowIfNull(child);
        AdoptChild(child);
        _children.Add(child);
        InvalidateLayout();
        return this;
    }

    /// <summary>
    /// Adds <paramref name="child"/>; with <paramref name="fill"/> it takes the rows the other children of this
    /// vertical stack leave, down to the bottom of the screen. A child that implements <see cref="IAllocatedHeight"/>,
    /// such as a transcript view, is told that height; any other child is measured within it. The fill child keeps the
    /// rows it measures at, up to that height, even when it draws fewer.
    /// </summary>
    /// <exception cref="InvalidOperationException">The stack is horizontal, or already has a fill child.</exception>
    public Stack Add(IComponent child, bool fill)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (!fill) return Add(child);
        if (Orientation != Orientation.Vertical)
            throw new InvalidOperationException("Only a vertical stack has a fill child.");
        if (_fill is not null)
            throw new InvalidOperationException("The stack already has a fill child.");
        Add(child);
        _fill = child;
        return this;
    }

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var maxWidth = constraints.MaxWidth;
        if (_children.Count == 0)
        {
            return new Measurement(0, 0);
        }

        return Orientation == Orientation.Vertical
            ? MeasureVertical(in context, maxWidth, Math.Min(constraints.MaxHeight, context.Height))
            : MeasureHorizontal(in context, maxWidth);
    }

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        if (Orientation == Orientation.Vertical)
        {
            RenderVertical(in context, maxWidth, ref output);
            return;
        }

        RenderHorizontal(in context, maxWidth, ref output);
    }

    public override bool HandleInput(in TuiInputEvent key)
    {
        foreach (var child in _children)
        {
            if (ChildAcceptsInput(child) && child.HandleInput(in key))
            {
                return true;
            }
        }

        return false;
    }

    private Measurement MeasureVertical(in RenderContext context, int maxWidth, int availableHeight)
    {
        var fillRows = FillRows(in context, maxWidth, availableHeight);
        var min = 0;
        var max = 0;
        var height = 0;
        var shown = 0;
        foreach (var child in _children)
        {
            if (!IsChildShown(child, in context)) continue;
            var fill = ReferenceEquals(child, _fill);
            var y = height + (shown > 0 ? Gap : 0);
            var measurement = MeasureChild(child, in context,
                LayoutConstraints.Loose(maxWidth, fill ? fillRows : context.Height), 0, y);
            var rows = fill ? Math.Min(measurement.Height, fillRows) : measurement.Height;
            if (rows <= 0) continue;
            min = Math.Max(min, measurement.MinWidth);
            max = Math.Max(max, measurement.MaxWidth);
            height = y + rows;
            shown++;
        }

        if (shown == 0) return new Measurement(0, 0, 0);
        return new Measurement(Math.Min(min, maxWidth), Math.Min(max, maxWidth), height);
    }

    // The rows left for the fill child once the other children and the gaps are placed; the fill child is told them.
    private int FillRows(in RenderContext context, int maxWidth, int availableHeight)
    {
        if (_fill is null || !IsChildShown(_fill, in context)) return 0;
        var used = 0;
        var placed = 1;
        foreach (var child in _children)
        {
            if (ReferenceEquals(child, _fill) || !IsChildShown(child, in context)) continue;
            var rows = MeasureChild(child, in context, LayoutConstraints.Loose(maxWidth, context.Height)).Height;
            if (rows <= 0) continue;
            used += rows;
            placed++;
        }

        var fillRows = Math.Max(1, availableHeight - used - (placed - 1) * Gap);
        if (_fill is IAllocatedHeight allocated) allocated.AllocateHeight(fillRows);
        return fillRows;
    }

    private Measurement MeasureHorizontal(in RenderContext context, int maxWidth)
    {
        var shown = 0;
        foreach (var child in _children)
            if (IsChildShown(child, in context)) shown++;
        if (shown == 0) return new Measurement(0, 0, 0);
        var min = Math.Max(0, (shown - 1) * Gap);
        var max = min;
        var height = 0;
        var x = 0;
        var remaining = maxWidth;
        foreach (var child in _children)
        {
            if (!IsChildShown(child, in context)) continue;
            var measurement = MeasureChild(child, in context,
                LayoutConstraints.Loose(maxWidth, context.Height), x, 0);
            min += measurement.MinWidth;
            max += measurement.MaxWidth;
            // The child is drawn at the width left to it, where it may wrap to more rows.
            var allocated = Math.Clamp(measurement.MaxWidth, 0, Math.Max(0, remaining));
            if (allocated > 0)
            {
                var rows = allocated == measurement.MaxWidth && remaining >= maxWidth
                    ? measurement.Height
                    : MeasureChild(child, in context, allocated).Height;
                height = Math.Max(height, rows);
            }

            remaining -= allocated + Gap;
            x += measurement.MaxWidth + Gap;
        }

        return new Measurement(Math.Min(min, maxWidth), Math.Min(max, maxWidth), height);
    }

    private void RenderVertical(in RenderContext context, int maxWidth, ref DisplayListBuilder output)
    {
        var fillRows = _fill is null ? 0 : FillRows(in context, maxWidth, context.Height - output.CursorY);
        var first = true;
        for (var i = 0; i < _children.Count; i++)
        {
            var child = _children[i];
            if (!IsChildShown(child, in context)) continue;
            var fill = ReferenceEquals(child, _fill);
            var rows = MeasureChild(child, in context,
                LayoutConstraints.Loose(maxWidth, fill ? fillRows : context.Height)).Height;
            if (fill) rows = Math.Min(rows, fillRows);
            if (rows <= 0) continue;
            if (!first)
            {
                for (var gap = 0; gap <= Gap; gap++)
                {
                    output.WriteLineBreak();
                }
            }

            var startY = output.CursorY;
            output.Render(child, in context, maxWidth);
            first = false;
            if (!fill) continue;
            // The fill child keeps the rows it measured at even when it draws fewer.
            for (var row = output.CursorY - startY + 1; row < rows; row++)
            {
                output.WriteLineBreak();
            }
        }
    }

    private void RenderHorizontal(in RenderContext context, int maxWidth, ref DisplayListBuilder output)
    {
        if (maxWidth <= 0)
        {
            return;
        }

        Span<char> gapBuffer = Gap > 0 ? stackalloc char[Math.Min(Gap, 256)] : [];
        if (gapBuffer.Length > 0)
        {
            gapBuffer.Fill(' ');
        }

        var remainingWidth = maxWidth;
        var startY = output.CursorY;
        var endX = output.CursorX;
        var endY = startY;
        var lastShown = _children.Count - 1;
        while (lastShown >= 0 && !IsChildShown(_children[lastShown], in context)) lastShown--;
        for (var i = 0; i < _children.Count; i++)
        {
            if (remainingWidth <= 0)
            {
                break;
            }

            if (!IsChildShown(_children[i], in context)) continue;
            var measurement = MeasureChild(_children[i], in context, remainingWidth);
            var allocatedWidth = Math.Clamp(measurement.MaxWidth, 0, remainingWidth);
            if (allocatedWidth <= 0)
            {
                continue;
            }

            var x = output.CursorX;
            if (output.CursorY != startY) output.MoveTo(x, startY);
            // A child that wraps keeps its later lines in its own column.
            var multiline = MeasureChild(_children[i], in context, allocatedWidth).Height > 1;
            var lineStart = output.LineStart;
            if (multiline) output.SetLineStart(x);
            output.Render(_children[i], in context, allocatedWidth);
            if (multiline) output.SetLineStart(lineStart);
            remainingWidth -= allocatedWidth;
            if (output.CursorY >= endY)
            {
                endY = output.CursorY;
                endX = output.CursorX;
            }

            if (output.CursorY != startY) output.MoveTo(x + allocatedWidth, startY);

            if (i < lastShown && Gap > 0)
            {
                var gapRemaining = Math.Min(Gap, remainingWidth);
                while (gapRemaining > 0)
                {
                    var count = Math.Min(gapRemaining, gapBuffer.Length);
                    output.Write(gapBuffer[..count], context.Theme.Text);
                    gapRemaining -= count;
                    remainingWidth -= count;
                }
            }
        }

        // Leave the cursor at the end of the lowest row, so what follows a wrapped child starts below it.
        if (endY != output.CursorY) output.MoveTo(endX, endY);
    }
}
