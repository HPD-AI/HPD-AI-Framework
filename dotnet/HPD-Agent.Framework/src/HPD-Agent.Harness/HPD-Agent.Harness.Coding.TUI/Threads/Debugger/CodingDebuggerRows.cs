using HPD.Agent.ToolHarness.Coding.Debugging;
using HPDOS.ToolHarnesses.Middleware;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// A debugger activity: a Debug call while it runs, how it ended when no debugger event says more, an execution or state
/// change, or a debug session's start and completion.
/// </summary>
/// <param name="ToolCallId">The Debug call, or the debug tree when there is none.</param>
/// <param name="Action">The debugger action.</param>
/// <param name="Label">The row's label, for example "• Debugging started".</param>
/// <param name="Lines">The lines under the label.</param>
/// <param name="IsActive">Whether the row will still change.</param>
/// <param name="IsError">Whether the activity failed.</param>
public sealed record CodingDebugActivityRow(
    string ToolCallId,
    string Action,
    string Label,
    IReadOnlyList<string> Lines,
    bool IsActive,
    bool IsError);

/// <summary>A debug session stopped: why, and where once the top frame is known.</summary>
/// <param name="DebugTreeId">The debug tree.</param>
/// <param name="DebugSessionId">The session.</param>
/// <param name="ThreadId">The stopped thread.</param>
/// <param name="SuspensionEpoch">Which stop of the session this is.</param>
/// <param name="Reason">Why it stopped.</param>
/// <param name="Summary">Where it stopped, once known.</param>
/// <param name="IsActive">Whether the session is still stopped here.</param>
public sealed record CodingDebugStoppedRow(
    string DebugTreeId,
    string DebugSessionId,
    int? ThreadId,
    long SuspensionEpoch,
    string Reason,
    DebugPrimaryStopAvailableEvent? Summary,
    bool IsActive)
{
    /// <summary>The row's label, for example "• Stopped · breakpoint at src/Foo.cs:12".</summary>
    public string Label => Summary is { DisplayPath: { } path, Line: { } line }
        ? $"• Stopped · {Reason} at {path}:{line}"
        : $"• Stopped · {Reason}";
}

/// <summary>The breakpoints one Debug call set, as they resolve and are hit.</summary>
/// <param name="Label">The row's label, for example "• Breakpoints +2 · 1/2 resolved".</param>
/// <param name="BreakpointKind">The kind of breakpoint.</param>
/// <param name="Before">The breakpoints before the call.</param>
/// <param name="After">The breakpoints now.</param>
/// <param name="Changes">What the call added and removed.</param>
/// <param name="Counts">How many are requested, resolved and hit.</param>
/// <param name="HitBreakpointClientIds">The breakpoints hit.</param>
/// <param name="SourcePreviews">The source around source breakpoints.</param>
/// <param name="Truncated">Whether details were left out.</param>
public sealed record CodingDebugBreakpointsRow(
    string Label,
    DebugBreakpointKind BreakpointKind,
    IReadOnlyList<DebugBreakpointSelectionEventItem> Before,
    IReadOnlyList<DebugBreakpointSelectionEventItem> After,
    IReadOnlyList<DebugBreakpointSelectionDelta> Changes,
    DebugBreakpointCounts Counts,
    IReadOnlySet<string> HitBreakpointClientIds,
    IReadOnlyList<DebugSourcePreview> SourcePreviews,
    bool Truncated);
