using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Layout;
using HPD.Agent.TUI.Threads;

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
        // HideBelow compares against the terminal's width. Content columns shrink and cut their text with "…" when
        // the line is too narrow for them.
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
        _agent.SetText($" · {agent}");
        _model.SetText($" · {model}");
        _session.SetText($"session: {session} · {thread}");
    }
}

/// <summary>
/// The bottom line: what the agent is doing (thinking, using a tool, responding, waiting for an answer), the keys that
/// matter now, and on the right the minimized questions or a problem. The key hints go away on narrow terminals.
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

    public void Show(ThreadActivityState activity, int minimizedQuestions, string? fault, Theme theme)
    {
        var running = activity.IsBusy;
        _state.SetText(activity.Phase switch
        {
            ThreadActivityPhase.Thinking => "● thinking",
            ThreadActivityPhase.Reasoning => "● reasoning",
            ThreadActivityPhase.Tool => activity.ActiveToolCount > 1 ? $"● {activity.ActiveToolCount} tools" : "● tool",
            ThreadActivityPhase.Responding => "● responding",
            ThreadActivityPhase.Waiting => "● waiting for you",
            _ => running ? "● running" : "idle"
        });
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

/// <summary>A two-column list for notice bodies: the left column as wide as its longest entry, the right one the rest.</summary>
internal static class Columns
{
    public static IComponent Two(IEnumerable<(string Left, string Right)> rows, Style leftStyle, Style rightStyle)
    {
        var grid = new Grid { ColumnGap = 2 }
            .AddColumn(SizePolicy.Content())
            .AddColumn(SizePolicy.Fill());
        foreach (var (left, right) in rows)
            grid.AddRow(new Text(left, leftStyle), new Text(right, rightStyle));
        return grid;
    }
}
