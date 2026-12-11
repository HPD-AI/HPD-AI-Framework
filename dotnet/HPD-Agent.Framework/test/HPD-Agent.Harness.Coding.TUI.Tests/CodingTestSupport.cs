using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.TUI;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Core;
using HPD.TUI.Rendering;
using HPD.TUI.Transcript;

namespace HPD.Agent.Harness.Coding.TUI.Tests;

/// <summary>
/// A thread projection with every coding extension, fed events directly, and its extension rows drawn through the
/// coding cells the way <see cref="CodingTranscript.AddCodingItems"/> and <see cref="CodingTranscript.AddCodingCells"/>
/// show them.
/// </summary>
internal sealed class CodingProjection
{
    public CodingProjection()
    {
        Projection = new ThreadProjection(new ThreadProjectionOptions
        {
            Extensions = [Exploration, Commands, Files, Debugger, Servers, SubAgents, Harness]
        });
    }

    public CodingExploration Exploration { get; } = new();
    public CodingCommands Commands { get; } = new();
    public CodingFileChanges Files { get; } = new();
    public CodingDebugger Debugger { get; } = new();
    public CodingLanguageServers Servers { get; } = new();
    public CodingSubAgents SubAgents { get; } = new();
    public CodingHarnessTools Harness { get; } = new();

    public ThreadProjection Projection { get; }

    public CodingCommandsState CommandState => Projection.GetState(Commands);
    public CodingExplorationState ExplorationState => Projection.GetState(Exploration);
    public CodingFileChangesState FileState => Projection.GetState(Files);
    public CodingDebuggerState DebugState => Projection.GetState(Debugger);
    public CodingLanguageServersState ServerState => Projection.GetState(Servers);
    public CodingSubAgentsState SubAgentState => Projection.GetState(SubAgents);
    public CodingHarnessToolsState HarnessState => Projection.GetState(Harness);

    public CodingProjection Apply(params AgentEvent[] events)
    {
        foreach (var evt in events)
            Projection.Apply(evt);
        return this;
    }

    /// <summary>Applies the events as read again after a reconnect.</summary>
    public CodingProjection Replay(params AgentEvent[] events)
    {
        foreach (var evt in events)
            Projection.Apply(evt, new ThreadEventContext { Phase = ThreadEventPhase.Replay });
        return this;
    }

    /// <summary>The extension rows in transcript order: timeline rows, and rows among a turn's work.</summary>
    public IReadOnlyList<ThreadExtensionRow> Rows() => RowsOf(Projection);

    public static IReadOnlyList<ThreadExtensionRow> RowsOf(ThreadProjection projection)
    {
        var rows = new List<ThreadExtensionRow>();
        foreach (var item in projection.Timeline)
        {
            switch (item)
            {
                case ThreadExtensionItem extension:
                    rows.Add(extension.Row);
                    break;
                case ThreadWorkItem work:
                    rows.AddRange(work.Work.Parts.OfType<ThreadExtensionPart>().Select(static part => part.Row));
                    break;
            }
        }
        return rows;
    }

    /// <summary>The tool call <paramref name="callId"/> among the turns' work.</summary>
    public ToolCall Tool(string callId)
        => Projection.WorkGroups
            .SelectMany(static work => work.Parts)
            .SelectMany(static part => part switch
            {
                ThreadToolPart tool => [tool.Tool],
                ThreadToolGroupPart group => group.Group.Tools,
                _ => Array.Empty<ToolCall>()
            })
            .Single(tool => tool.CallId == callId);

    public IReadOnlyList<T> Payloads<T>() => Rows().Select(static row => row.Payload).OfType<T>().ToArray();

    public string Render(int width = 100, int height = 40, CodingHarnessTuiTheme? theme = null, TranscriptRenderers? renderers = null)
        => TuiCapture.RenderToString(View(height, theme, renderers), width, height, trimTrailingBlankLines: true);

    public string RenderAnsi(int width = 100, int height = 40, CodingHarnessTuiTheme? theme = null)
        => TuiCapture.RenderToAnsi(View(height, theme, null), width, height);

    public TranscriptModel Transcript()
    {
        var transcript = new TranscriptModel();
        foreach (var row in Rows())
        {
            if (CodingCells.Of(row.Payload) is { } cell)
                transcript.Add(new TranscriptEntry(row.ItemId, cell, row.ItemId, row.Depth));
        }
        return transcript;
    }

    private TranscriptView View(int height, CodingHarnessTuiTheme? theme, TranscriptRenderers? renderers)
        => new(Transcript(), renderers ?? new TranscriptRenderers().AddCodingCells(theme), new TranscriptViewOptions { Height = height });
}

/// <summary>The cell <see cref="CodingTranscript.AddCodingItems"/> creates for each coding payload.</summary>
internal static class CodingCells
{
    public static TranscriptCell? Of(object payload)
        => payload switch
        {
            CodingExplorationRow row => new CodingExplorationCell(row),
            CodingCommandRow row => new CodingCommandCell(row),
            CodingFileChangeRow row => new CodingFileChangeCell(row),
            CodingDiagnosticsRow row => new CodingDiagnosticsCell(row),
            CodingHarnessToolsRow row => new CodingHarnessToolsCell(row),
            CodingSubAgentRow row => new CodingSubAgentCell(row),
            CodingDebugActivityRow row => new CodingDebugActivityCell(row),
            CodingDebugStoppedRow row => new CodingDebugStoppedCell(row),
            CodingDebugBreakpointsRow row => new CodingDebugBreakpointsCell(row),
            _ => null
        };

    public static string Plain(IComponent component, int width = 100, int height = 40)
        => TuiCapture.RenderToString(component, width, height, trimTrailingBlankLines: true);

    public static string Ansi(IComponent component, int width = 100, int height = 40)
        => TuiCapture.RenderToAnsi(component, width, height);
}
