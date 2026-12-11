using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Core;
using HPD.TUI.Models;

namespace HPD.Agent.Harness.Coding.TUI;

/// <summary>
/// A page showing a coding extension's state from a thread's projection. It draws again when the projection's extension
/// state changes.
/// </summary>
/// <typeparam name="TState">The extension's state.</typeparam>
public abstract class CodingPage<TState> : Component
{
    private bool _attached;

    private protected CodingPage(ThreadProjection projection, ThreadEventExtension<TState> extension, CodingHarnessTuiTheme? theme)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(extension);
        Projection = projection;
        Extension = extension;
        Theme = theme ?? CodingHarnessTuiTheme.Default;
    }

    /// <summary>The projection the page reads.</summary>
    public ThreadProjection Projection { get; }

    /// <summary>The extension whose state the page shows.</summary>
    public ThreadEventExtension<TState> Extension { get; }

    /// <summary>The page's colors.</summary>
    public CodingHarnessTuiTheme Theme { get; }

    /// <summary>The extension's state now.</summary>
    protected TState State => Projection.GetState(Extension);

    /// <inheritdoc />
    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var maxWidth = constraints.MaxWidth;
        return new Measurement(Math.Min(20, maxWidth), Math.Max(Math.Min(20, maxWidth), Math.Min(120, maxWidth)), Math.Max(1, CountRows()));
    }

    /// <summary>How many rows the page draws.</summary>
    private protected abstract int CountRows();

    /// <inheritdoc />
    protected override void OnAttached()
    {
        base.OnAttached();
        if (_attached)
            return;
        _attached = true;
        Projection.Changed += OnProjectionChanged;
    }

    /// <inheritdoc />
    protected override void OnDetached()
    {
        if (_attached)
        {
            _attached = false;
            Projection.Changed -= OnProjectionChanged;
        }
        base.OnDetached();
    }

    private void OnProjectionChanged(ThreadChangeSet changes)
    {
        if (changes.IsReset || (changes.State & ThreadStateChanges.Extensions) != 0)
            InvalidateLayout();
    }

    private protected static void WriteLine(ref DisplayListBuilder output, string text, int maxWidth, Style style, bool first = false)
    {
        if (!first)
            output.WriteLineBreak();
        CodingText.WriteClipped(text, maxWidth, style, ref output);
    }

    private protected static CommandDescriptor GoTo(PageNavigation navigation, string name, string pageId, string title, string description)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        return new CommandDescriptor(name, _ => navigation.GoTo(pageId)) { Title = title, Description = description };
    }
}

/// <summary>The commands that run in the foreground and background, and the last ten that ended, each with its last output.</summary>
public sealed class CodingCommandsPage : CodingPage<CodingCommandsState>
{
    /// <summary>The page's id.</summary>
    public const string PageId = "hpd.coding.commands";

    private const int TailRows = 6;

    /// <summary>Shows <paramref name="commands"/>' state from <paramref name="projection"/>.</summary>
    public CodingCommandsPage(ThreadProjection projection, CodingCommands commands, CodingHarnessTuiTheme? theme = null)
        : base(projection, commands, theme)
    {
    }

    private IReadOnlyList<CodingCommandRow> Commands
        => State.ActiveForeground.Concat(State.ActiveBackground).Concat(State.RecentCompleted)
            .DistinctBy(static row => row.CommandId)
            .OrderByDescending(static row => row.StartedAt ?? row.CompletedAt)
            .ToArray();

    private protected override int CountRows()
        => 2 + Commands.Sum(static row => 4 + Math.Min(TailRows, Math.Max(1, row.Output.Count)));

    /// <inheritdoc />
    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        output.Write("Coding commands".AsSpan(), Theme.ResolveCommandState(CodingCommandState.Running, context.Theme));
        var commands = Commands;
        if (commands.Count == 0)
        {
            WriteLine(ref output, "No command state observed.", maxWidth, Theme.ResolveMuted(context.Theme));
            return;
        }
        foreach (var command in commands)
        {
            output.WriteLineBreak();
            WriteLine(ref output, $"{command.Verb} {command.DisplayCommand}", maxWidth, Theme.ResolveCommandState(command.State, context.Theme));
            WriteLine(ref output, "  " + Metadata(command), maxWidth, Theme.ResolveMuted(context.Theme));
            CodingCommandPageText.WriteTail(command, TailRows, maxWidth, Theme, in context, ref output);
        }
    }

    private static string Metadata(CodingCommandRow command)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(command.WorkingDirectory))
            parts.Add(command.WorkingDirectory);
        if (command.ProcessId is { } pid)
            parts.Add($"pid {pid}");
        if (command.ExitCode is { } exitCode)
            parts.Add($"exit {exitCode}");
        if (command.CompletionKind is { } completion)
            parts.Add(completion.ToString());
        parts.Add(command.DisplayCommand);
        if (command.Duration is { } duration)
            parts.Add(CodingCommandText.FormatDuration((long)duration.TotalMilliseconds));
        if (command.StdoutBytes > 0)
            parts.Add($"stdout {CodingCommandText.FormatBytes(command.StdoutBytes)}");
        if (command.StderrBytes > 0)
            parts.Add($"stderr {CodingCommandText.FormatBytes(command.StderrBytes)}");
        if (command.OutputTruncated || command.CombinedBytesDiscarded > 0)
            parts.Add("truncated");
        if (command.OutputEventsSuppressed)
            parts.Add("suppressed");
        if (command.BinaryOutputObserved)
            parts.Add("binary");
        if (command.Artifacts.Count > 0)
            parts.Add("artifacts");
        return string.Join("  ", parts.Where(static part => !string.IsNullOrWhiteSpace(part)));
    }
}

/// <summary>The commands running in the background: handle, directory, how long they have run, and their last output.</summary>
public sealed class CodingBackgroundCommandsPage : CodingPage<CodingCommandsState>
{
    /// <summary>The page's id.</summary>
    public const string PageId = "hpd.coding.background";

    private const int TailRows = 8;
    private readonly TimeProvider _time;

    /// <summary>Shows <paramref name="commands"/>' background commands from <paramref name="projection"/>.</summary>
    /// <param name="projection">The thread's projection.</param>
    /// <param name="commands">The commands extension.</param>
    /// <param name="theme">The colors, or the default.</param>
    /// <param name="time">The clock for how long commands have run; the system clock by default.</param>
    public CodingBackgroundCommandsPage(
        ThreadProjection projection,
        CodingCommands commands,
        CodingHarnessTuiTheme? theme = null,
        TimeProvider? time = null)
        : base(projection, commands, theme)
        => _time = time ?? TimeProvider.System;

    private protected override int CountRows()
        => 2 + State.ActiveBackground.Sum(static row => 5 + Math.Min(TailRows, Math.Max(1, row.Output.Count)));

    /// <inheritdoc />
    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        output.Write("Background commands".AsSpan(), Theme.ResolveCommandState(CodingCommandState.Backgrounded, context.Theme));
        var commands = State.ActiveBackground;
        if (commands.Count == 0)
        {
            WriteLine(ref output, "No active background commands.", maxWidth, Theme.ResolveMuted(context.Theme));
            return;
        }
        foreach (var command in commands)
        {
            output.WriteLineBreak();
            WriteLine(ref output, $"• {command.DisplayCommand}", maxWidth, Theme.ResolveCommandState(command.State, context.Theme));
            Detail(ref output, "handle", command.OperationId ?? command.CommandId, maxWidth, in context);
            if (!string.IsNullOrWhiteSpace(command.WorkingDirectory))
                Detail(ref output, "cwd", command.WorkingDirectory, maxWidth, in context);
            Detail(ref output, "state", StateText(command), maxWidth, in context);
            CodingCommandPageText.WriteTail(command, TailRows, maxWidth, Theme, in context, ref output);
        }
    }

    private void Detail(ref DisplayListBuilder output, string label, string value, int maxWidth, in RenderContext context)
    {
        output.WriteLineBreak();
        output.Write($"  {label} ".AsSpan(), Theme.ResolvePrefix(context.Theme));
        CodingText.WriteClipped(value, maxWidth - label.Length - 3, Theme.ResolveMuted(context.Theme), ref output);
    }

    private string StateText(CodingCommandRow command)
    {
        if (!command.IsActive)
            return command.ExitCode is { } exitCode
                ? $"{command.State.ToString().ToLowerInvariant()} exit {exitCode}"
                : command.State.ToString().ToLowerInvariant();
        if ((command.BackgroundedAt ?? command.StartedAt) is not { } started)
            return "running";
        var elapsed = _time.GetUtcNow() - started;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        return elapsed.TotalSeconds < 60 ? $"running {(int)elapsed.TotalSeconds}s"
            : elapsed.TotalMinutes < 60 ? $"running {(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s"
            : $"running {(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m";
    }
}

internal static class CodingCommandPageText
{
    // The last output lines, wrapped to the width, then how many lines are left out.
    public static void WriteTail(CodingCommandRow command, int tailRows, int maxWidth, CodingHarnessTuiTheme theme,
        in RenderContext context, ref DisplayListBuilder output)
    {
        var width = Math.Max(1, maxWidth - 2);
        var rows = command.Output
            .SelectMany(line => CodingText.Wrap(line.Text, width).Select(part => line with { Text = part }))
            .ToList();
        if (rows.Count == 0)
        {
            output.WriteLineBreak();
            output.Write("  no output observed".AsSpan(), theme.ResolveMuted(context.Theme));
            return;
        }
        var tail = rows.TakeLast(tailRows).ToArray();
        foreach (var line in tail)
        {
            output.WriteLineBreak();
            output.Write("  ".AsSpan(), theme.ResolvePrefix(context.Theme));
            var style = line.Stream == CodingCommandOutputStream.Stderr
                ? theme.ResolveCommandErrorOutput(context.Theme)
                : theme.ResolveCommandOutput(context.Theme);
            CodingText.WriteClipped(line.Text, width, style, ref output);
        }
        var omitted = rows.Count - tail.Length + command.OutputWindow.OmittedLineCount;
        if (omitted > 0)
        {
            output.WriteLineBreak();
            output.Write($"  ... +{omitted} lines".AsSpan(), theme.ResolveMuted(context.Theme));
        }
    }
}

/// <summary>The language servers in use: id, status and root, and any message.</summary>
public sealed class LanguageServerStatusPage : CodingPage<CodingLanguageServersState>
{
    /// <summary>The page's id.</summary>
    public const string PageId = "hpd.coding.language-servers";

    /// <summary>Shows <paramref name="servers"/>' state from <paramref name="projection"/>.</summary>
    public LanguageServerStatusPage(ThreadProjection projection, CodingLanguageServers servers, CodingHarnessTuiTheme? theme = null)
        : base(projection, servers, theme)
    {
    }

    /// <summary>The <c>/lsp</c> command, which opens the page.</summary>
    public static CommandDescriptor Command(PageNavigation navigation)
        => GoTo(navigation, "lsp", PageId, "Language servers", "Inspect activated language servers.");

    private protected override int CountRows()
        => 1 + Math.Max(1, State.Servers.Sum(static server => string.IsNullOrWhiteSpace(server.Message) ? 1 : 2));

    /// <inheritdoc />
    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        output.Write("Language servers".AsSpan(), Theme.ResolveLabel(context.Theme));
        var servers = State.Servers;
        if (servers.Count == 0)
        {
            WriteLine(ref output, "No language servers are active in this runtime.", maxWidth, Theme.ResolveMuted(context.Theme));
            return;
        }
        foreach (var server in servers)
        {
            WriteLine(ref output, $"• {server.ServerId}  {server.Status.ToString().ToLowerInvariant()}  {server.Root}", maxWidth,
                Theme.ResolveText(context.Theme));
            if (!string.IsNullOrWhiteSpace(server.Message))
                WriteLine(ref output, $"  {server.Message}", maxWidth, Theme.ResolveMuted(context.Theme));
        }
    }
}

/// <summary>The debug trees: status, breakpoints, threads, sessions and stops, breakpoint locations, and recent output.</summary>
public sealed class DebugStatusPage : CodingPage<CodingDebuggerState>
{
    /// <summary>The page's id.</summary>
    public const string PageId = "hpd.coding.debug";

    private const int MaxBreakpoints = 12;
    private const int MaxOutput = 8;

    /// <summary>Shows <paramref name="debugger"/>'s state from <paramref name="projection"/>.</summary>
    public DebugStatusPage(ThreadProjection projection, CodingDebugger debugger, CodingHarnessTuiTheme? theme = null)
        : base(projection, debugger, theme)
    {
    }

    /// <summary>The <c>/debug</c> command, which opens the page.</summary>
    public static CommandDescriptor Command(PageNavigation navigation)
        => GoTo(navigation, "debug", PageId, "Debugger", "Inspect debugger sessions, breakpoints, and bounded output.");

    private protected override int CountRows()
    {
        var debug = State;
        return 2 + debug.Trees.Values.Sum(tree =>
            3 +
            debug.Sessions.Values.Count(session => session.DebugTreeId == tree.DebugTreeId) +
            debug.BreakpointSelections.Where(selection => selection.DebugTreeId == tree.DebugTreeId)
                .Sum(selection => Math.Min(MaxBreakpoints, selection.After.Count)) +
            (tree.DroppedOutputRecords > 0 ? 1 : 0) +
            Math.Min(MaxOutput, tree.Output.Count));
    }

    /// <inheritdoc />
    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        var muted = Theme.ResolveMuted(context.Theme);
        output.Write("Debugger".AsSpan(), Theme.ResolveLabel(context.Theme));
        var debug = State;
        if (debug.Trees.Count == 0)
        {
            WriteLine(ref output, "No debugger sessions are retained.", maxWidth, muted);
            return;
        }
        foreach (var tree in debug.Trees.Values.OrderByDescending(static tree => tree.LastChanged))
        {
            WriteLine(ref output, $"• {tree.Status.ToLowerInvariant()}  {tree.AdapterId ?? "adapter"}  {Short(tree.DebugTreeId)}",
                maxWidth, Theme.ResolveText(context.Theme));
            WriteLine(ref output, $"  breakpoints {tree.Breakpoints.Verified}/{tree.Breakpoints.Requested} verified, {tree.Breakpoints.Pending} pending",
                maxWidth, muted);
            WriteLine(ref output, $"  threads {tree.ThreadCount}  modules {tree.ModuleCount}  sources {tree.SourceCount}", maxWidth, muted);
            foreach (var session in debug.Sessions.Values
                         .Where(session => session.DebugTreeId == tree.DebugTreeId)
                         .OrderBy(static session => session.DebugSessionId, StringComparer.Ordinal))
            {
                var location = session.CurrentStop is { DisplayPath: { } path, Line: { } line } ? $" · {path}:{line}" : "";
                WriteLine(ref output, $"  session {Short(session.DebugSessionId)} · {session.Status.ToLowerInvariant()}{location}", maxWidth, muted);
            }
            foreach (var selection in debug.BreakpointSelections
                         .Where(selection => selection.DebugTreeId == tree.DebugTreeId)
                         .OrderBy(static selection => selection.Kind)
                         .ThenBy(static selection => selection.ToolCallId, StringComparer.Ordinal))
            {
                foreach (var breakpoint in selection.After.Take(MaxBreakpoints))
                {
                    var location = breakpoint.DisplayPath is { } path
                        ? $"{path}:{breakpoint.ResolvedLine ?? breakpoint.RequestedLine}"
                        : breakpoint.SafeDisplayName ?? breakpoint.Kind.ToString();
                    var status = breakpoint.Verified ? "●" : breakpoint.Acknowledged ? "○" : "!";
                    WriteLine(ref output, $"  {status} {location}", maxWidth, muted);
                }
            }
            if (tree.DroppedOutputRecords > 0)
                WriteLine(ref output, $"  output dropped {tree.DroppedOutputRecords} records", maxWidth, muted);
            foreach (var text in tree.Output.TakeLast(MaxOutput))
                WriteLine(ref output, $"  {text.ReplaceLineEndings(" ")}", maxWidth, muted);
        }
    }

    private static string Short(string value) => value.Length <= 8 ? value : value[..8];
}
