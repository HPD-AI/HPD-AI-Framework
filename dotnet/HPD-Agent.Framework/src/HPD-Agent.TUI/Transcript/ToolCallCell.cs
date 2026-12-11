using System.Text.Json;
using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Layout;
using HPD.TUI.Markdown;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI;

/// <summary>Where a tool call is.</summary>
public enum ToolCallStatus
{
    /// <summary>The call started and has no result yet.</summary>
    Running,

    /// <summary>The call returned a result.</summary>
    Completed,

    /// <summary>The function threw, or the execution failed before the call returned.</summary>
    Failed,

    /// <summary>The execution was cancelled before the call returned.</summary>
    Cancelled
}

/// <summary>One tool call as the transcript shows it.</summary>
/// <param name="CallId">The call id.</param>
/// <param name="Name">The tool's name.</param>
/// <param name="Arguments">The call's arguments; empty until they arrive.</param>
/// <param name="Status">Where the call is.</param>
/// <param name="Result">The result, once the call returned.</param>
public sealed record ToolCallInfo(
    string CallId,
    string Name,
    ToolCallArguments Arguments,
    ToolCallStatus Status,
    ToolResultPayload? Result);

/// <summary>A transcript cell showing a tool call. Register its renderer with <see cref="AgentTranscriptRenderers.AddAgentCells"/>.</summary>
/// <param name="Call">The call.</param>
public sealed record ToolCallCell(ToolCallInfo Call) : TranscriptCell;

/// <summary>Registers renderers for the cells the agent transcript mapping creates.</summary>
public static class AgentTranscriptRenderers
{
    private const int MaxArgumentsLength = 200;
    private const int MaxResultLength = 400;

    /// <summary>Registers the <see cref="ToolCallCell"/> renderer.</summary>
    /// <param name="renderers">The renderers to add to.</param>
    /// <returns><paramref name="renderers"/>.</returns>
    public static TranscriptRenderers AddAgentCells(this TranscriptRenderers renderers)
    {
        ArgumentNullException.ThrowIfNull(renderers);
        return renderers.Add<ToolCallCell>(RenderToolCall);
    }

    private static IComponent RenderToolCall(TranscriptRenderContext<ToolCallCell> context)
    {
        var call = context.Cell.Call;
        var theme = context.Theme;
        var style = call.Status switch
        {
            ToolCallStatus.Completed => theme.Success,
            ToolCallStatus.Failed => theme.Error,
            ToolCallStatus.Cancelled => theme.Warning,
            _ => theme.Accent
        };
        var indent = context.Indent;
        var body = new Stack(Orientation.Vertical)
            .Add(new Text($"• {call.Name}", style))
            .Add(TranscriptRendering.Prefix(new Text(Summary(call), theme.Border), "└ ", "  "));
        if (ResultText(call.Result) is { Length: > 0 } result)
            body.Add(TranscriptRendering.Prefix(new Text(result, theme.Text), "│ ", "│ "));
        return indent.Length == 0 ? body : TranscriptRendering.Prefix(body, indent, indent);
    }

    private static string Summary(ToolCallInfo call)
    {
        var arguments = call.Arguments.IsValidJson ? call.Arguments.Root.ToString() : call.Arguments.RawJson;
        var status = call.Status switch
        {
            ToolCallStatus.Running => "running",
            ToolCallStatus.Completed => "done",
            ToolCallStatus.Failed => "failed",
            _ => "cancelled"
        };
        return string.IsNullOrWhiteSpace(arguments) ? status : $"{Truncate(arguments, MaxArgumentsLength)} · {status}";
    }

    private static string? ResultText(ToolResultPayload? result)
    {
        if (result is null)
            return null;
        if (!string.IsNullOrWhiteSpace(result.Text))
            return Truncate(result.Text, MaxResultLength);
        if (result.Json is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } json)
            return Truncate(json.GetRawText(), MaxResultLength);
        return null;
    }

    private static string Truncate(string value, int maximum)
    {
        var line = value.ReplaceLineEndings(" ");
        return line.Length <= maximum ? line : line[..(maximum - 1)] + "…";
    }
}
