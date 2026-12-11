using HPD.TUI.Markdown;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI;

/// <summary>What <see cref="AgentThread.MapTranscript"/> shows and how.</summary>
public sealed record AgentTranscriptOptions
{
    /// <summary>Whether reasoning is shown. Defaults to true.</summary>
    public bool ShowReasoning { get; init; } = true;

    /// <summary>The muted title shown above reasoning. Defaults to "Thinking".</summary>
    public string ReasoningTitle { get; init; } = "Thinking";

    /// <summary>Options for the streams of assistant and reasoning messages; null for the defaults.</summary>
    public MarkdownStreamOptions? Markdown { get; init; }

    /// <summary>
    /// Creates the cell for a tool call each time the call changes; return null to hide the call. Null shows a
    /// <see cref="ToolCallCell"/>.
    /// </summary>
    public Func<ToolCallInfo, TranscriptCell?>? ToolCell { get; init; }
}
