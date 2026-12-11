using HPD.TUI.Core;
using HPD.TUI.Rendering;

namespace HPD.TUI.Layout;

/// <summary>Lays out cells in columns and rows.</summary>
/// <remarks>
/// Column widths are resolved in three steps. <see cref="SizePolicy.Fixed"/> columns take their width first.
/// <see cref="SizePolicy.Content"/> columns take the width of their widest cell; when they do not all fit, each
/// shrinks in proportion to how much wider it is than its <see cref="GridColumn.MinWidth"/>, and a line that no longer
/// fits is cut with an ellipsis instead of wrapping. <see cref="SizePolicy.Fill"/> columns share what is left by weight.
/// </remarks>
public sealed class Grid : Component
{
    private readonly List<GridColumn> _columns = [];
    private readonly List<GridRow> _rows = [];
    private Terminal.TerminalGrid? _scratchGrid;

    public int ColumnGap { get; init; } = 1;

    public int RowGap { get; init; }

    public IReadOnlyList<GridColumn> Columns => _columns;

    public IReadOnlyList<GridRow> Rows => _rows;

    public override ComponentDependencies Dependencies => ComponentDependencies.Static;

    public Grid AddColumn(SizePolicy width)
    {
        _columns.Add(new GridColumn(width));
        InvalidateLayout();
        return this;
    }

    public Grid AddColumn(GridColumn column)
    {
        _columns.Add(column);
        InvalidateLayout();
        return this;
    }

    public Grid AddRow(params IComponent[] cells)
    {
        ArgumentNullException.ThrowIfNull(cells);
        return AddRow(new GridRow(cells));
    }

    public Grid AddRow(GridRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (_columns.Count == 0)
        {
            throw new InvalidOperationException("Cannot add a row before adding columns.");
        }

        if (row.Cells.Count > _columns.Count)
        {
            throw new InvalidOperationException("Row has more cells than the grid has columns.");
        }

        AdoptChildren(row.Cells);
        _rows.Add(row);
        InvalidateLayout();
        return this;
    }

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var maxWidth = constraints.MaxWidth;
        if (_columns.Count == 0)
        {
            return new Measurement(0, 0);
        }

        Span<int> widths = _columns.Count <= 32 ? stackalloc int[_columns.Count] : new int[_columns.Count];
        Span<int> layoutWidths = _columns.Count <= 32 ? stackalloc int[_columns.Count] : new int[_columns.Count];
        CalculateColumnWidths(in context, maxWidth, widths, layoutWidths);

        var width = 0;
        for (var i = 0; i < widths.Length; i++)
        {
            width += widths[i];
        }

        width += Math.Max(0, (CountShownColumns(in context) - 1) * ColumnGap);
        width = Math.Min(width, maxWidth);

        var height = 0;
        for (var i = 0; i < _rows.Count; i++)
        {
            height += CalculateRowHeight(in context, _rows[i], layoutWidths, context.Height);
        }

        height += Math.Max(0, _rows.Count - 1) * RowGap;
        return new Measurement(Math.Min(width, maxWidth), width, height);
    }

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        if (_columns.Count == 0 || _rows.Count == 0 || maxWidth <= 0)
        {
            return;
        }

        Span<int> widths = _columns.Count <= 32 ? stackalloc int[_columns.Count] : new int[_columns.Count];
        Span<int> layoutWidths = _columns.Count <= 32 ? stackalloc int[_columns.Count] : new int[_columns.Count];
        CalculateColumnWidths(in context, maxWidth, widths, layoutWidths);

        var originX = output.CursorX;
        var rowY = output.CursorY;

        for (var rowIndex = 0; rowIndex < _rows.Count; rowIndex++)
        {
            var row = _rows[rowIndex];
            var rowHeight = CalculateRowHeight(in context, row, layoutWidths, Math.Max(1, context.Height - rowY));
            var x = originX;

            for (var columnIndex = 0; columnIndex < _columns.Count; columnIndex++)
            {
                if (!IsColumnShown(in context, columnIndex)) continue;
                if (columnIndex < row.Cells.Count)
                {
                    RenderCell(row.Cells[columnIndex], _columns[columnIndex], new LayoutRect(x, rowY, widths[columnIndex], rowHeight),
                        layoutWidths[columnIndex], in context, ref output);
                }

                x += widths[columnIndex] + ColumnGap;
            }

            rowY += rowHeight + RowGap;
            if (rowIndex < _rows.Count - 1)
            {
                output.MoveTo(originX, rowY);
            }
        }
    }

    public override bool HandleInput(in TuiInputEvent key)
    {
        foreach (var row in _rows)
        {
            foreach (var cell in row.Cells)
            {
                if (ChildAcceptsInput(cell) && cell.HandleInput(in key))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal void CalculateColumnWidths(in RenderContext context, int maxWidth, Span<int> destination)
    {
        Span<int> layoutWidths = _columns.Count <= 32 ? stackalloc int[_columns.Count] : new int[_columns.Count];
        CalculateColumnWidths(in context, maxWidth, destination, layoutWidths);
    }

    // destination receives each column's width; layoutWidths the width its cells are laid out at, which is wider than
    // the column for a Content column that was shrunk, so its cells are cut rather than wrapped.
    private void CalculateColumnWidths(in RenderContext context, int maxWidth, Span<int> destination, Span<int> layoutWidths)
    {
        if (destination.Length < _columns.Count || layoutWidths.Length < _columns.Count)
        {
            throw new ArgumentException("Destination is smaller than the column count.", nameof(destination));
        }

        var available = Math.Max(0, maxWidth - Math.Max(0, (CountShownColumns(in context) - 1) * ColumnGap));
        var fillWeight = 0;
        var contentWidth = 0;
        var contentMinimum = 0;

        for (var i = 0; i < _columns.Count; i++)
        {
            var column = _columns[i];
            destination[i] = 0;
            layoutWidths[i] = 0;
            if (!IsColumnShown(in context, i)) continue;

            switch (column.Width.Kind)
            {
                case SizePolicyKind.Fixed:
                    destination[i] = Math.Min(available, column.Width.Value);
                    available -= destination[i];
                    break;
                case SizePolicyKind.Content:
                    layoutWidths[i] = Math.Min(maxWidth, MeasureContentColumn(in context, i, maxWidth));
                    contentWidth += layoutWidths[i];
                    contentMinimum += Math.Min(layoutWidths[i], column.MinWidth);
                    break;
                case SizePolicyKind.Fill:
                    fillWeight += column.Width.Value;
                    break;
            }
        }

        if (contentWidth <= available)
        {
            for (var i = 0; i < _columns.Count; i++)
                if (_columns[i].Width.Kind == SizePolicyKind.Content) destination[i] = layoutWidths[i];
            available -= contentWidth;
        }
        else
        {
            ShrinkContentColumns(layoutWidths, destination, available, contentWidth, contentMinimum);
            available = 0;
        }

        for (var i = 0; i < _columns.Count; i++)
            if (_columns[i].Width.Kind != SizePolicyKind.Content) layoutWidths[i] = destination[i];

        if (fillWeight <= 0 || available <= 0)
        {
            return;
        }

        var remaining = available;
        for (var i = 0; i < _columns.Count; i++)
        {
            if (_columns[i].Width.Kind != SizePolicyKind.Fill || !IsColumnShown(in context, i))
            {
                continue;
            }

            var width = available * _columns[i].Width.Value / fillWeight;
            if (width == 0)
            {
                width = 1;
            }

            width = Math.Min(width, remaining);
            destination[i] = width;
            remaining -= width;
        }

        for (var i = 0; remaining > 0 && i < _columns.Count; i++)
        {
            if (_columns[i].Width.Kind != SizePolicyKind.Fill || !IsColumnShown(in context, i))
            {
                continue;
            }

            destination[i]++;
            remaining--;
        }

        for (var i = 0; i < _columns.Count; i++)
            if (_columns[i].Width.Kind == SizePolicyKind.Fill) layoutWidths[i] = destination[i];
    }

    // Content columns that do not fit keep their minimum and share the rest in proportion to how much wider than their
    // minimum they want to be. When not even the minimums fit, they are given left to right.
    private void ShrinkContentColumns(ReadOnlySpan<int> natural, Span<int> destination, int available, int total, int minimum)
    {
        if (minimum >= available)
        {
            for (var i = 0; i < _columns.Count; i++)
            {
                if (_columns[i].Width.Kind != SizePolicyKind.Content || natural[i] == 0) continue;
                destination[i] = Math.Min(available, Math.Min(natural[i], _columns[i].MinWidth));
                available -= destination[i];
            }

            return;
        }

        var extra = available - minimum;
        var wanted = total - minimum;
        var given = 0;
        for (var i = 0; i < _columns.Count; i++)
        {
            if (_columns[i].Width.Kind != SizePolicyKind.Content) continue;
            var floor = Math.Min(natural[i], _columns[i].MinWidth);
            destination[i] = floor + (int)((long)(natural[i] - floor) * extra / wanted);
            given += destination[i];
        }

        for (var i = 0; given < available && i < _columns.Count; i++)
        {
            if (_columns[i].Width.Kind != SizePolicyKind.Content || destination[i] >= natural[i]) continue;
            destination[i]++;
            given++;
        }
    }

    // A column is hidden below its breakpoint, or when every cell placed in it is hidden.
    private bool IsColumnShown(in RenderContext context, int columnIndex)
    {
        var hideBelow = _columns[columnIndex].HideBelow;
        if (hideBelow > 0 && context.ViewportWidth < hideBelow) return false;
        var hasCell = false;
        foreach (var row in _rows)
        {
            if (columnIndex >= row.Cells.Count) continue;
            hasCell = true;
            if (IsChildShown(row.Cells[columnIndex], in context)) return true;
        }

        return !hasCell;
    }

    private int CountShownColumns(in RenderContext context)
    {
        var count = 0;
        for (var i = 0; i < _columns.Count; i++)
            if (IsColumnShown(in context, i)) count++;
        return count;
    }

    private int MeasureContentColumn(in RenderContext context, int columnIndex, int maxWidth)
    {
        var width = 0;
        foreach (var row in _rows)
        {
            if (columnIndex >= row.Cells.Count)
            {
                continue;
            }

            var padding = _columns[columnIndex].Padding.Horizontal;
            width = Math.Max(width, MeasureChild(row.Cells[columnIndex], in context, maxWidth).MaxWidth + padding);
        }

        return width;
    }

    private int CalculateRowHeight(in RenderContext context, GridRow row, ReadOnlySpan<int> widths, int maxHeight)
    {
        if (row.Height.Kind == SizePolicyKind.Fixed)
        {
            return Math.Max(1, Math.Min(row.Height.Value, maxHeight));
        }

        var height = row.Height.Kind == SizePolicyKind.Fixed ? row.Height.Value : 1;
        for (var columnIndex = 0; columnIndex < row.Cells.Count; columnIndex++)
        {
            var column = _columns[columnIndex];
            var cellWidth = Math.Max(0, widths[columnIndex] - column.Padding.Horizontal);
            if (cellWidth <= 0)
            {
                continue;
            }

            var measurement = MeasureChild(row.Cells[columnIndex], in context, cellWidth);
            height = Math.Max(height, measurement.Height + column.Padding.Vertical);
        }

        return Math.Max(1, Math.Min(height, maxHeight));
    }

    private void RenderCell(IComponent cell, GridColumn column, LayoutRect rect, int layoutWidth, in RenderContext context,
        ref DisplayListBuilder output)
    {
        if (rect.IsEmpty || !IsChildShown(cell, in context))
        {
            return;
        }

        var contentRect = rect.Inset(column.Padding);
        if (contentRect.IsEmpty)
        {
            return;
        }

        // A shrunk Content column lays its cell out at the cell's own width and cuts what does not fit.
        var layoutContentWidth = Math.Max(contentRect.Width, layoutWidth - column.Padding.Horizontal);
        var grid = RentScratchGrid(layoutContentWidth, contentRect.Height);
        TuiCapture.RenderRegionToGrid(cell, grid, in context);
        var usedLines = Math.Min(contentRect.Height, TuiCapture.GetUsedLineCount(grid));

        for (var y = 0; y < usedLines; y++)
        {
            var lineWidth = MeasureCapturedLine(grid, y);
            if (lineWidth > contentRect.Width)
            {
                output.MoveTo(contentRect.X, contentRect.Y + y);
                WriteTruncatedLineTo(grid, y, contentRect.Width, ref output);
                continue;
            }

            var offset = column.Alignment switch
            {
                Alignment.Center => Math.Max(0, (contentRect.Width - lineWidth) / 2),
                Alignment.End => Math.Max(0, contentRect.Width - lineWidth),
                _ => 0
            };

            output.MoveTo(contentRect.X + offset, contentRect.Y + y);
            WriteCapturedLineTo(grid, y, Math.Max(0, contentRect.Width - offset), ref output);
        }
    }

    private Terminal.TerminalGrid RentScratchGrid(int width, int height)
    {
        if (_scratchGrid is { } grid &&
            grid.Width == width &&
            grid.Height == height)
        {
            return grid;
        }

        _scratchGrid?.Dispose();
        _scratchGrid = new Terminal.TerminalGrid(width, height);
        return _scratchGrid;
    }

    private static int MeasureCapturedLine(Terminal.TerminalGrid grid, int y)
    {
        var width = 0;
        for (var x = 0; x < grid.Width; x++)
        {
            var cell = grid.GetCell(x, y);
            if (cell.IsContinuation)
            {
                continue;
            }

            if (!grid.GetGrapheme(cell).SequenceEqual(" "))
            {
                width = x + 1;
            }
        }

        return width;
    }

    private static void WriteCapturedLineTo(Terminal.TerminalGrid grid, int y, int maxWidth, ref DisplayListBuilder output)
    {
        if (maxWidth <= 0)
        {
            return;
        }

        var writtenWidth = 0;
        for (var x = 0; x < grid.Width && writtenWidth < maxWidth; x++)
        {
            var cell = grid.GetCell(x, y);
            if (cell.IsContinuation)
            {
                continue;
            }

            if (writtenWidth + cell.DisplayWidth > maxWidth)
            {
                break;
            }

            output.Write(
                grid.GetGrapheme(cell),
                cell.Style,
                new TerminalRunMetadata(grid.GetHyperlink(cell)));
            writtenWidth += cell.DisplayWidth;
        }
    }

    // Writes the start of a line that is wider than maxWidth and ends it with an ellipsis in the style of the last cell.
    private static void WriteTruncatedLineTo(Terminal.TerminalGrid grid, int y, int maxWidth, ref DisplayListBuilder output)
    {
        if (maxWidth <= 0)
        {
            return;
        }

        var keep = maxWidth - 1;
        var writtenWidth = 0;
        var style = Style.Default;
        for (var x = 0; x < grid.Width; x++)
        {
            var cell = grid.GetCell(x, y);
            if (cell.IsContinuation)
            {
                continue;
            }

            if (writtenWidth + cell.DisplayWidth > keep)
            {
                style = cell.Style;
                break;
            }

            output.Write(grid.GetGrapheme(cell), cell.Style, new TerminalRunMetadata(grid.GetHyperlink(cell)));
            writtenWidth += cell.DisplayWidth;
            style = cell.Style;
        }

        output.Write('…', style);
    }
}

public readonly record struct GridColumn(SizePolicy Width)
{
    public Thickness Padding { get; init; }

    /// <summary>
    /// The terminal width (<see cref="RenderContext.ViewportWidth"/>), in columns, below which this column is hidden:
    /// it takes no width and no gap, and its cells are not drawn. Zero never hides it. The grid's own width does not
    /// matter, so a nested grid hides its columns at the same terminal width as the outer one.
    /// </summary>
    public int HideBelow { get; init; }

    /// <summary>
    /// The narrowest a <see cref="SizePolicy.Content"/> column shrinks to when the columns do not fit; a narrower cell
    /// keeps its own width. Defaults to 1.
    /// </summary>
    public int MinWidth { get; init; } = 1;

    public Alignment Alignment { get; init; } = Alignment.Start;
}

public sealed class GridRow
{
    private readonly IComponent[] _cells;

    public GridRow(IComponent[] cells)
    {
        _cells = cells;
    }

    public IReadOnlyList<IComponent> Cells => _cells;

    public SizePolicy Height { get; init; } = SizePolicy.Content();
}
