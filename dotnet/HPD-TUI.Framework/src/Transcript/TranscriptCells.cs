using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Markdown;

namespace HPD.TUI.Transcript;

/// <summary>
/// What a transcript entry shows. Derive a record from this for your own cells and register a renderer for it with
/// <see cref="TranscriptRenderers.Add{TCell}"/>.
/// </summary>
public abstract record TranscriptCell;

/// <summary>A component shown as-is, such as a user message.</summary>
/// <param name="Body">The component.</param>
public sealed record TextCell(IComponent Body) : TranscriptCell
{
    /// <summary>Creates a cell showing plain text.</summary>
    /// <param name="text">The text.</param>
    public TextCell(string text)
        : this(new Text(text ?? throw new ArgumentNullException(nameof(text))))
    {
    }
}

/// <summary>A Markdown message, which may still be streaming. The transcript redraws as the stream changes.</summary>
/// <param name="Stream">The message.</param>
/// <param name="Title">An optional muted title shown above the message, such as "reasoning".</param>
public sealed record MarkdownCell(MarkdownStream Stream, string? Title = null) : TranscriptCell;

/// <summary>A short status line with an optional body.</summary>
/// <param name="Title">The line.</param>
/// <param name="Body">An optional body shown indented below the line.</param>
/// <param name="Severity">Sets the marker and color.</param>
public sealed record NoticeCell(
    string Title,
    IComponent? Body = null,
    TranscriptSeverity Severity = TranscriptSeverity.Info) : TranscriptCell;

/// <summary>Any component, with an optional bold label above it.</summary>
/// <param name="Component">The component.</param>
/// <param name="Label">An optional label; when set the component is indented below it.</param>
public sealed record ComponentCell(IComponent Component, string? Label = null) : TranscriptCell;
