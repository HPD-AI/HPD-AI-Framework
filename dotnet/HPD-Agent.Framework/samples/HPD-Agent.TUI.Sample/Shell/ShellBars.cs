using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Layout;

namespace HPD.Agent.TUI.Sample.Shell;

/// <summary>The app's colors: the default theme with the HPD cyan as accent.</summary>
internal static class Brand
{
    public static readonly Style Cyan = new(new Color(70, 205, 230), Color.Default);
    public static readonly Style Muted = new(Color.Gray, Color.Default);

    public static Theme Theme { get; } = Theme.Default with { Accent = Cyan, Blue = Cyan };
}

/// <summary>
/// The top line: <c>HPD Agent · agent · model ───── session · thread</c>. Below 100 columns the model goes, below 70
/// the agent, below 50 the session; the app name stays.
/// </summary>
internal sealed class HeaderBar
{
    private readonly Text _agent = new("", Brand.Muted);
    private readonly Text _model = new("", Brand.Muted);
    private readonly Text _session = new("", Brand.Muted);

    public HeaderBar(string appName)
    {
        // Breakpoints go on the grid's columns: a column compares against the grid's width (the terminal's here),
        // where a Breakpoint inside a column would compare against the column's own width.
        View = new Grid { ColumnGap = 0 }
            .AddColumn(SizePolicy.Content())
            .AddColumn(new GridColumn(SizePolicy.Content()) { HideBelow = 70 })
            .AddColumn(new GridColumn(SizePolicy.Content()) { HideBelow = 100 })
            .AddColumn(new GridColumn(SizePolicy.Fill()) { Padding = new Thickness(0, 1, 0, 1) })
            .AddColumn(new GridColumn(SizePolicy.Content()) { HideBelow = 50 })
            .AddRow(new Text(appName, Brand.Cyan), _agent, _model, new Separator(), _session);
    }

    public IComponent View { get; }

    public void Show(string agent, string model, string session, string thread)
    {
        // Grid content columns do not shrink, so long names are cut here to keep the line on one row.
        _agent.SetText($" · {Cut(agent, 16)}");
        _model.SetText($" · {Cut(model, 20)}");
        _session.SetText($"session: {Cut(session, 20)} · {thread}");
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

}

/// <summary>
/// The bottom line: whether a turn is running, the keys that matter now, and on the right the minimized questions or
/// the last fault. The key hints go away on narrow terminals.
/// </summary>
internal sealed class StatusBar
{
    private readonly Text _state = new("idle", Brand.Muted);
    private readonly Text _hints = new("", Brand.Muted);
    private readonly Text _right = new("", Brand.Muted);

    public StatusBar()
    {
        View = new Grid { ColumnGap = 0 }
            .AddColumn(SizePolicy.Content())
            .AddColumn(new GridColumn(SizePolicy.Content()) { HideBelow = 60 })
            .AddColumn(new GridColumn(SizePolicy.Fill()) { Padding = new Thickness(0, 1, 0, 1) })
            .AddColumn(SizePolicy.Content())
            .AddRow(_state, _hints, new Separator(), _right);
    }

    public IComponent View { get; }

    public void Show(bool running, int minimizedQuestions, string? fault, Theme theme)
    {
        _state.SetText(running ? "● running" : "idle");
        _state.SetStyle(running ? theme.Accent : Brand.Muted);
        _hints.SetText(running ? " · Esc cancel · /help" : " · /help · Ctrl+C quit");

        if (fault is not null)
        {
            _right.SetText(fault);
            _right.SetStyle(theme.Error);
        }
        else if (minimizedQuestions > 0)
        {
            _right.SetText(minimizedQuestions == 1 ? "1 question · /questions" : $"{minimizedQuestions} questions · /questions");
            _right.SetStyle(theme.Warning);
        }
        else
        {
            _right.SetText(" ");
            _right.SetStyle(Brand.Muted);
        }
    }
}

/// <summary>A two-column list for notice bodies.</summary>
/// <remarks>
/// Built from stacks rather than a <see cref="Grid"/>: a notice body is drawn through the transcript's line prefix,
/// which draws stacks and text but leaves a grid blank.
/// </remarks>
internal static class Columns
{
    public static IComponent Two(IEnumerable<(string Left, string Right)> rows, Style leftStyle, Style rightStyle)
    {
        var list = rows.ToList();
        var width = list.Count == 0 ? 0 : list.Max(static row => row.Left.Length) + 2;
        var stack = new Stack(Orientation.Vertical);
        foreach (var (left, right) in list)
        {
            stack.Add(new Stack(Orientation.Horizontal)
                .Add(new Text(left.PadRight(width), leftStyle))
                .Add(new Text(right, rightStyle)));
        }

        return stack;
    }
}
