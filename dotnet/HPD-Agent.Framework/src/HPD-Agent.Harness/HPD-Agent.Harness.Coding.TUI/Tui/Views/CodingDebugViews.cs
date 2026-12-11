using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.ToolHarness.Coding.Debugging;
using HPD.TUI.Core;
using HPD.TUI.Views;
using HPDOS.ToolHarnesses.Middleware;

namespace HPD.Agent.Harness.Coding.TUI;

/// <summary>The bodies of the debugger's stopped and breakpoint cells.</summary>
internal static class CodingDebugViews
{
    /// <summary>The source around the stop, the current line marked "▶"; or a line saying the frame is not known yet.</summary>
    public static IComponent Stopped(CodingDebugStoppedRow row, CodingHarnessTuiTheme theme)
    {
        var summary = row.Summary;
        var preview = summary?.SourcePreview;
        var hunks = preview?.Hunks.Select(hunk => new AnnotatedSourceHunk(hunk.Lines.Select((text, offset) =>
        {
            var line = hunk.StartLine + offset;
            var current = line == summary?.Line;
            return new AnnotatedSourceLine(
                line,
                text,
                current ? [new SourceAnnotation("▶", SourceAnnotationTone.Current)] : [],
                current && summary?.FrameName is { } name ? name : null,
                current ? SourceLineEmphasis.Current : SourceLineEmphasis.None);
        }).ToArray())).ToArray();
        if (hunks is null or { Length: 0 })
        {
            var detail = summary?.InspectionSucceeded == false
                ? $"Location unavailable ({summary.SafeFailureCode})"
                : summary?.FrameName ?? "Collecting top frame…";
            return new CodingTextRowsView([detail], theme);
        }
        return new AnnotatedSourceView(
            new AnnotatedSourceDocument(preview?.DisplayPath ?? summary?.DisplayPath, preview?.Language, hunks, preview?.Truncated == true),
            theme.SourceTheme);
    }

    /// <summary>Source breakpoints on their source lines; other breakpoints as one row each.</summary>
    public static IComponent Breakpoints(CodingDebugBreakpointsRow row, CodingHarnessTuiTheme theme)
        => row.SourcePreviews.Count > 0
            ? new AnnotatedSourceView(SourceDocument(row), theme.SourceTheme)
            : new CodingTextRowsView(Rows(row), theme);

    private static string[] Rows(CodingDebugBreakpointsRow row)
        => row.After.Select(item => $"{Marker(row, item)} {DisplayLabel(item)} · {Status(item)}")
            .Concat(row.Before
                .Where(item => row.Changes.Any(change =>
                    change.ClientBreakpointId == item.ClientBreakpointId && change.Kind == DebugBreakpointSelectionDeltaKind.Removed))
                .Select(item => $"− {DisplayLabel(item)} · removed"))
            .Concat(row.Truncated ? ["… breakpoint details truncated"] : [])
            .ToArray();

    private static AnnotatedSourceDocument SourceDocument(CodingDebugBreakpointsRow row)
    {
        var removedIds = row.Changes
            .Where(static change => change.Kind == DebugBreakpointSelectionDeltaKind.Removed)
            .Select(static change => change.ClientBreakpointId)
            .ToHashSet(StringComparer.Ordinal);
        var items = row.After.Concat(row.Before.Where(item => removedIds.Contains(item.ClientBreakpointId)))
            .GroupBy(static item => (item.DisplayPath, item.ResolvedLine ?? item.RequestedLine))
            .ToDictionary(static group => group.Key, static group => group.Last());
        var changes = row.Changes.ToDictionary(static change => change.ClientBreakpointId, static change => change.Kind, StringComparer.Ordinal);
        return new AnnotatedSourceDocument(
            row.SourcePreviews.Count == 1 ? row.SourcePreviews[0].DisplayPath : null,
            row.SourcePreviews.Count == 1 ? row.SourcePreviews[0].Language : null,
            row.SourcePreviews.SelectMany(preview => preview.Hunks.Select(hunk =>
                new AnnotatedSourceHunk(hunk.Lines.Select((text, offset) =>
                {
                    var line = hunk.StartLine + offset;
                    if (!items.TryGetValue((preview.DisplayPath, (long?)line), out var item))
                        return new AnnotatedSourceLine(line, text, []);
                    changes.TryGetValue(item.ClientBreakpointId, out var change);
                    var marker = change == DebugBreakpointSelectionDeltaKind.Removed ? "−" : Marker(row, item);
                    return new AnnotatedSourceLine(
                        line,
                        text,
                        [new SourceAnnotation(marker, Tone(item, change), Status(item))],
                        Trailing(item, change),
                        item.Verified ? SourceLineEmphasis.Subtle : SourceLineEmphasis.Warning);
                }).ToArray()))).ToArray(),
            row.Truncated || row.SourcePreviews.Any(static preview => preview.Truncated),
            row.Truncated ? "breakpoint details truncated" : null);
    }

    private static string DisplayLabel(DebugBreakpointSelectionEventItem item)
        => item.SafeDisplayName is { Length: > 0 } name ? $"{KindLabel(item.Kind)}: {name}" : KindLabel(item.Kind);

    private static string KindLabel(DebugBreakpointKind kind)
        => kind switch
        {
            DebugBreakpointKind.Source => "Source",
            DebugBreakpointKind.Function => "Function",
            DebugBreakpointKind.Exception => "Exception",
            DebugBreakpointKind.Data => "Data",
            DebugBreakpointKind.Instruction => "Instruction",
            _ => "Breakpoint"
        };

    private static string Marker(CodingDebugBreakpointsRow row, DebugBreakpointSelectionEventItem item)
        => row.HitBreakpointClientIds.Contains(item.ClientBreakpointId) ? "●"
            : item.Condition is not null ? "◆"
            : item.HitCondition is not null ? "◈"
            : item.LogMessage is not null ? "◇"
            : item.Verified ? "◆"
            : item.Acknowledged ? "○"
            : "!";

    private static SourceAnnotationTone Tone(DebugBreakpointSelectionEventItem item, DebugBreakpointSelectionDeltaKind change)
        => change == DebugBreakpointSelectionDeltaKind.Removed ? SourceAnnotationTone.Removed
            : item.Verified ? SourceAnnotationTone.Success
            : item.Acknowledged ? SourceAnnotationTone.Warning
            : SourceAnnotationTone.Error;

    private static string Status(DebugBreakpointSelectionEventItem item)
        => item.Verified ? "resolved"
            : item.Acknowledged ? item.SafeMessage ?? "pending"
            : item.SafeMessage ?? "not acknowledged";

    private static string? Trailing(DebugBreakpointSelectionEventItem item, DebugBreakpointSelectionDeltaKind change)
    {
        var parts = new List<string>();
        if (change == DebugBreakpointSelectionDeltaKind.Added)
            parts.Add("added");
        if (change == DebugBreakpointSelectionDeltaKind.Removed)
            parts.Add("removed");
        if (item.Condition is not null)
            parts.Add($"when {item.Condition}");
        if (item.HitCondition is not null)
            parts.Add($"hit {item.HitCondition}");
        if (item.LogMessage is not null)
            parts.Add($"log {item.LogMessage}");
        if (item.ResolvedLine is { } resolved && item.RequestedLine is { } requested && resolved != requested)
            parts.Add($"resolved from requested line {requested}");
        if (!item.Verified)
            parts.Add(Status(item));
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }
}
