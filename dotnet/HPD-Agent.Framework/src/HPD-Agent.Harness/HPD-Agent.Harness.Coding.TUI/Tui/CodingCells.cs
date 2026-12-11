using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.TUI;
using HPD.TUI.Core;
using HPD.TUI.Transcript;

namespace HPD.Agent.Harness.Coding.TUI;

/// <summary>A <see cref="CodingExplorationRow"/> in a transcript.</summary>
public sealed record CodingExplorationCell(CodingExplorationRow Row) : TranscriptCell;

/// <summary>A <see cref="CodingCommandRow"/> in a transcript.</summary>
public sealed record CodingCommandCell(CodingCommandRow Row) : TranscriptCell;

/// <summary>A <see cref="CodingFileChangeRow"/> in a transcript.</summary>
public sealed record CodingFileChangeCell(CodingFileChangeRow Row) : TranscriptCell;

/// <summary>A <see cref="CodingDiagnosticsRow"/> in a transcript.</summary>
public sealed record CodingDiagnosticsCell(CodingDiagnosticsRow Row) : TranscriptCell;

/// <summary>A <see cref="CodingHarnessToolsRow"/> in a transcript.</summary>
public sealed record CodingHarnessToolsCell(CodingHarnessToolsRow Row) : TranscriptCell;

/// <summary>A <see cref="CodingSubAgentRow"/> in a transcript.</summary>
public sealed record CodingSubAgentCell(CodingSubAgentRow Row) : TranscriptCell;

/// <summary>A <see cref="CodingDebugActivityRow"/> in a transcript.</summary>
public sealed record CodingDebugActivityCell(CodingDebugActivityRow Row) : TranscriptCell;

/// <summary>A <see cref="CodingDebugStoppedRow"/> in a transcript.</summary>
public sealed record CodingDebugStoppedCell(CodingDebugStoppedRow Row) : TranscriptCell;

/// <summary>A <see cref="CodingDebugBreakpointsRow"/> in a transcript.</summary>
public sealed record CodingDebugBreakpointsCell(CodingDebugBreakpointsRow Row) : TranscriptCell;

/// <summary>Shows the coding extensions' rows in a transcript.</summary>
public static class CodingTranscript
{
    /// <summary>
    /// Shows the rows of the coding extensions (<see cref="CodingExploration"/>, <see cref="CodingCommands"/>,
    /// <see cref="CodingFileChanges"/>, <see cref="CodingHarnessTools"/>, <see cref="CodingSubAgents"/> and
    /// <see cref="CodingDebugger"/>) as the coding cells. Commands stay live while they run, even after their turn, and
    /// so do debugger activities and stops; other rows follow their turn. Register a payload again afterwards to replace
    /// its cell; draw the cells with <see cref="AddCodingCells"/>.
    /// </summary>
    public static AgentTranscriptOptions AddCodingItems(this AgentTranscriptOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options
            .Item<CodingExplorationRow>(static row => new CodingExplorationCell(row))
            .Item<CodingCommandRow>(static row => new CodingCommandCell(row), static row => !row.IsActive)
            .Item<CodingFileChangeRow>(static row => new CodingFileChangeCell(row))
            .Item<CodingDiagnosticsRow>(static row => new CodingDiagnosticsCell(row))
            .Item<CodingHarnessToolsRow>(static row => new CodingHarnessToolsCell(row))
            .Item<CodingSubAgentRow>(static row => new CodingSubAgentCell(row))
            .Item<CodingDebugActivityRow>(static row => new CodingDebugActivityCell(row), static row => !row.IsActive)
            .Item<CodingDebugStoppedRow>(static row => new CodingDebugStoppedCell(row), static row => !row.IsActive)
            .Item<CodingDebugBreakpointsRow>(static row => new CodingDebugBreakpointsCell(row));
    }

    /// <summary>
    /// Draws the coding cells: a bold label line, then the cell's body indented under it, in <paramref name="theme"/>
    /// (<see cref="CodingHarnessTuiTheme.Default"/> when null). Add a renderer for a cell type afterwards to replace it.
    /// </summary>
    public static TranscriptRenderers AddCodingCells(this TranscriptRenderers renderers, CodingHarnessTuiTheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(renderers);
        theme ??= CodingHarnessTuiTheme.Default;
        return renderers
            .Add<CodingExplorationCell>(context => Labeled(context, context.Cell.Row.IsActive ? "• Exploring" : "• Explored",
                new CodingExplorationView(context.Cell.Row, theme), theme))
            .Add<CodingCommandCell>(context => Labeled(context, $"• {context.Cell.Row.Label} {context.Cell.Row.DisplayCommand}",
                new CodingCommandView(context.Cell.Row, theme), theme))
            .Add<CodingFileChangeCell>(context => Labeled(context, context.Cell.Row.Label,
                new CodingFileChangeView(context.Cell.Row, theme), theme))
            .Add<CodingDiagnosticsCell>(context => Labeled(context, $"• Diagnostics {context.Cell.Row.Path}",
                new CodingDiagnosticsView(context.Cell.Row, theme), theme))
            .Add<CodingHarnessToolsCell>(context => Labeled(context, "• Coding tools",
                new CodingTextRowsView([context.Cell.Row.Summary], theme, "  └ ", theme.ResolveText), theme))
            .Add<CodingSubAgentCell>(context => Labeled(context, SubAgentLabel(context.Cell.Row),
                new CodingSubAgentView(context.Cell.Row, theme), theme))
            .Add<CodingDebugActivityCell>(context => Labeled(context, context.Cell.Row.Label,
                new CodingTextRowsView(context.Cell.Row.Lines, theme), theme))
            .Add<CodingDebugStoppedCell>(context => Labeled(context, context.Cell.Row.Label,
                CodingDebugViews.Stopped(context.Cell.Row, theme), theme))
            .Add<CodingDebugBreakpointsCell>(context => Labeled(context, context.Cell.Row.Label,
                CodingDebugViews.Breakpoints(context.Cell.Row, theme), theme));
    }

    private static string SubAgentLabel(CodingSubAgentRow row)
    {
        var marker = row.State is CodingSubAgentState.Failed or CodingSubAgentState.Cancelled ? "■" : "•";
        var task = string.IsNullOrWhiteSpace(row.TaskName) ? "" : $" · {row.TaskName}";
        return $"{marker} {row.RoleName}{task}";
    }

    private static IComponent Labeled<TCell>(TranscriptRenderContext<TCell> context, string label, IComponent body, CodingHarnessTuiTheme theme)
        where TCell : TranscriptCell
        => new CodingLabeledView(label, context.Indent, body, theme);
}
