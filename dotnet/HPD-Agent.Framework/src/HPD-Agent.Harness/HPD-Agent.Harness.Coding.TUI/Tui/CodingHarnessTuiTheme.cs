using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.TUI.Core;
using HPD.TUI.Views;

namespace HPD.Agent.Harness.Coding.TUI;

/// <summary>
/// Colors for the coding cells and pages. A style left null falls back to the terminal theme; <see cref="Default"/>
/// sets them all.
/// </summary>
public sealed class CodingHarnessTuiTheme
{
    public static CodingHarnessTuiTheme Default { get; } = CreateDefault();

    public Style? Label { get; init; }
    public Style? Prefix { get; init; }
    public Style? Muted { get; init; }
    public Style? Text { get; init; }

    public Style? CommandRunning { get; init; }
    public Style? CommandBackgrounded { get; init; }
    public Style? CommandCompleted { get; init; }
    public Style? CommandFailed { get; init; }
    public Style? CommandCancelled { get; init; }
    public Style? CommandOutput { get; init; }
    public Style? CommandErrorOutput { get; init; }

    public Style? DiffAdded { get; init; }
    public Style? DiffRemoved { get; init; }
    public Style? DiffContext { get; init; }
    public Style? DiffGutter { get; init; }

    public Style? DiagnosticError { get; init; }
    public Style? DiagnosticWarning { get; init; }

    public Style? DebugRunning { get; init; }
    public Style? DebugStopped { get; init; }
    public Style? DebugFailed { get; init; }
    public Style? DebugBreakpointVerified { get; init; }
    public Style? DebugBreakpointPending { get; init; }
    public Style? DebugBreakpointRejected { get; init; }
    public Style? DebugCurrentLine { get; init; }
    public Style? SourceLineNumber { get; init; }
    public Style? SourceGutter { get; init; }
    public Style? SourceTrailingAnnotation { get; init; }


    public Style ResolveLabel(Theme theme)
        => Label ?? new Style(Color.Default, Color.Default, TextAttributes.Bold);

    public Style ResolvePrefix(Theme theme)
        => Prefix ?? theme.Border;

    public Style ResolveMuted(Theme theme)
        => Muted ?? theme.Border;

    public Style ResolveText(Theme theme)
        => Text ?? theme.Text;

    public Style ResolveCommandState(CodingCommandState state, Theme theme)
        => state switch
        {
            CodingCommandState.Completed => CommandCompleted ?? theme.Success,
            CodingCommandState.Failed or CodingCommandState.TimedOut => CommandFailed ?? theme.Error,
            CodingCommandState.Cancelled => CommandCancelled ?? theme.Warning,
            CodingCommandState.Backgrounded => CommandBackgrounded ?? theme.Accent,
            CodingCommandState.Running => CommandRunning ?? theme.Border,
            _ => CommandOutput ?? theme.Border
        };

    public Style ResolveCommandOutput(Theme theme)
        => CommandOutput ?? theme.Border;

    public Style ResolveCommandErrorOutput(Theme theme)
        => CommandErrorOutput ?? theme.Warning;

    public Style ResolveDiffAdded(Theme theme, Color background)
        => DiffAdded ?? new Style(theme.Success.Foreground, background);

    public Style ResolveDiffRemoved(Theme theme, Color background)
        => DiffRemoved ?? new Style(theme.Error.Foreground, background);

    public Style ResolveDiffContext(Theme theme)
        => DiffContext ?? theme.Text;

    public Style ResolveDiffGutter(Theme theme, Color background)
        => DiffGutter ?? (background.IsDefault ? theme.Border : new Style(theme.Border.Foreground, background));

    public Style ResolveDiagnosticError(Theme theme)
        => DiagnosticError ?? theme.Error;

    public Style ResolveDiagnosticWarning(Theme theme)
        => DiagnosticWarning ?? theme.Warning;

    public Style ResolveDebugRunning(Theme theme) => DebugRunning ?? theme.Accent;
    public Style ResolveDebugStopped(Theme theme) => DebugStopped ?? theme.Warning;
    public Style ResolveDebugFailed(Theme theme) => DebugFailed ?? theme.Error;
    public Style ResolveDebugBreakpointVerified(Theme theme) => DebugBreakpointVerified ?? theme.Success;
    public Style ResolveDebugBreakpointPending(Theme theme) => DebugBreakpointPending ?? theme.Warning;
    public Style ResolveDebugBreakpointRejected(Theme theme) => DebugBreakpointRejected ?? theme.Error;
    public Style ResolveDebugCurrentLine(Theme theme) => DebugCurrentLine ?? theme.Accent;
    public Style ResolveSourceGutter(Theme theme, Color background)
        => SourceGutter ?? SourceLineNumber ?? ResolveDiffGutter(theme, background);
    public Style ResolveSourceTrailingAnnotation(Theme theme)
        => SourceTrailingAnnotation ?? ResolveMuted(theme);





    /// <summary>
    /// The theme for source excerpts (diffs, breakpoints, stops) drawn by HPD-TUI's <see cref="AnnotatedSourceView"/>:
    /// diff styles for added, removed and context lines, the breakpoint styles for resolved, pending and rejected
    /// annotations, and the current-line style for the current line.
    /// </summary>
    public AnnotatedSourceTheme SourceTheme => _sourceTheme ??= new AnnotatedSourceTheme
    {
        Muted = Muted,
        Gutter = SourceGutter ?? SourceLineNumber ?? DiffGutter,
        Context = DiffContext,
        Added = DiffAdded,
        Removed = DiffRemoved,
        Success = DebugBreakpointVerified,
        Warning = DebugBreakpointPending,
        Error = DebugBreakpointRejected,
        Current = DebugCurrentLine,
        TrailingNote = SourceTrailingAnnotation ?? Muted
    };

    private AnnotatedSourceTheme? _sourceTheme;

    private static CodingHarnessTuiTheme CreateDefault()
        => new()
        {
            Label = new Style(new Color(255, 205, 105), Color.Default, TextAttributes.Bold),
            Prefix = new Style(new Color(120, 190, 170), Color.Default),
            Muted = new Style(new Color(120, 128, 145), Color.Default),
            Text = new Style(new Color(218, 222, 232), Color.Default),

            CommandRunning = new Style(new Color(255, 198, 109), Color.Default),
            CommandBackgrounded = new Style(new Color(170, 145, 255), Color.Default),
            CommandCompleted = new Style(new Color(108, 210, 140), Color.Default),
            CommandFailed = new Style(new Color(255, 105, 120), Color.Default),
            CommandCancelled = new Style(new Color(155, 160, 172), Color.Default),
            CommandOutput = new Style(new Color(206, 211, 222), Color.Default),
            CommandErrorOutput = new Style(new Color(255, 135, 125), Color.Default),

            DiffAdded = new Style(new Color(92, 200, 125), new Color(24, 62, 38)),
            DiffRemoved = new Style(new Color(245, 105, 115), new Color(82, 34, 30)),
            DiffContext = new Style(new Color(170, 177, 190), Color.Default),

            DiagnosticError = new Style(new Color(255, 95, 110), Color.Default),
            DiagnosticWarning = new Style(new Color(255, 205, 105), Color.Default),

            DebugRunning = new Style(new Color(105, 185, 255), Color.Default),
            DebugStopped = new Style(new Color(255, 205, 105), Color.Default),
            DebugFailed = new Style(new Color(255, 95, 110), Color.Default),
            DebugBreakpointVerified = new Style(new Color(108, 210, 140), Color.Default),
            DebugBreakpointPending = new Style(new Color(255, 205, 105), Color.Default),
            DebugBreakpointRejected = new Style(new Color(255, 95, 110), Color.Default),
            DebugCurrentLine = new Style(new Color(120, 190, 255), new Color(30, 48, 74)),
            SourceLineNumber = new Style(new Color(120, 128, 145), Color.Default),
            SourceGutter = new Style(new Color(140, 150, 170), Color.Default),
            SourceTrailingAnnotation = new Style(new Color(145, 155, 175), Color.Default)
        };
}
