using HPD.TUI.Layout;

namespace HPD.TUI.Models;

public sealed class TableModel<T> : TuiModel
{
    private string? _title;
    private string? _caption;
    private string _emptyText = "No rows";
    private bool _showHeader = true;
    private bool _showRowSeparators;
    private BorderSpec _border = BorderSpec.None;

    private readonly List<TableColumn<T>> _columns = [];
    private readonly List<T> _rows = [];

    public string? Title
    {
        get => _title;
        set => Set(ref _title, value);
    }

    public string? Caption
    {
        get => _caption;
        set => Set(ref _caption, value);
    }

    public string EmptyText
    {
        get => _emptyText;
        set => Set(ref _emptyText, value ?? string.Empty);
    }

    public bool ShowHeader
    {
        get => _showHeader;
        set => Set(ref _showHeader, value);
    }

    public bool ShowRowSeparators
    {
        get => _showRowSeparators;
        set => Set(ref _showRowSeparators, value);
    }

    public BorderSpec Border
    {
        get => _border;
        set => Set(ref _border, value);
    }

    public IReadOnlyList<TableColumn<T>> Columns => _columns;

    public IReadOnlyList<T> Rows => _rows;

    public TableModel<T> AddColumn(TableColumn<T> column)
    {
        _columns.Add(column ?? throw new ArgumentNullException(nameof(column)));
        OnChanged();
        return this;
    }

    public TableModel<T> AddColumn(string header, Func<T, string> value, int priority = 0)
    {
        return AddColumn(new TableColumn<T>(header, value) { Priority = priority });
    }

    public TableModel<T> AddRow(T row)
    {
        _rows.Add(row);
        OnChanged();
        return this;
    }

    /// <summary>Replaces every row.</summary>
    public TableModel<T> ReplaceRows(IEnumerable<T> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        _rows.Clear();
        _rows.AddRange(rows);
        OnChanged();
        return this;
    }

    /// <summary>Replaces the row at <paramref name="index"/>.</summary>
    public TableModel<T> SetRow(int index, T row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _rows.Count);
        _rows[index] = row;
        OnChanged();
        return this;
    }

    /// <summary>Removes the row at <paramref name="index"/>.</summary>
    public TableModel<T> RemoveRow(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _rows.Count);
        _rows.RemoveAt(index);
        OnChanged();
        return this;
    }

    /// <summary>Removes every row.</summary>
    public TableModel<T> Clear()
    {
        if (_rows.Count == 0) return this;
        _rows.Clear();
        OnChanged();
        return this;
    }

    public static TableModel<T> From(IEnumerable<T> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var model = new TableModel<T>();
        foreach (var row in rows)
        {
            model.AddRow(row);
        }

        return model;
    }
}

public sealed class TableColumn<T>
{
    public TableColumn(string header, Func<T, string> value)
    {
        Header = header ?? throw new ArgumentNullException(nameof(header));
        Value = value ?? throw new ArgumentNullException(nameof(value));
    }

    public string Header { get; }

    public Func<T, string> Value { get; }

    public SizePolicy Width { get; init; } = SizePolicy.Content();

    public Alignment Alignment { get; init; } = Alignment.Start;

    public OverflowPolicy Overflow { get; init; } = OverflowPolicy.Ellipsis;

    public int Priority { get; init; }
}
