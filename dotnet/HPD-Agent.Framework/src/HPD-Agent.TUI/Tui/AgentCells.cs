using System.Text.Json;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Layout;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI;

/// <summary>A transcript cell showing one tool call. Register its renderer with <see cref="AgentTranscriptRenderers.AddAgentCells"/>.</summary>
/// <param name="Call">The call, as it was when the cell was made.</param>
public sealed record ToolCallCell(ToolCall Call) : TranscriptCell;

/// <summary>
/// A transcript cell showing a run of consecutive tool calls as one row: "Used 3 tools · multiply ×2, add". A run of
/// one call shows that call. Register its renderer with <see cref="AgentTranscriptRenderers.AddAgentCells"/>.
/// </summary>
/// <param name="Group">The run, as it was when the cell was made.</param>
/// <param name="Expanded">Whether each call is listed under the summary.</param>
public sealed record ToolGroupCell(ThreadToolGroup Group, bool Expanded = false) : TranscriptCell;

/// <summary>Registers renderers for the cells the agent transcript mapping creates.</summary>
public static class AgentTranscriptRenderers
{
    private const int MaxArgumentsLength = 200;
    private const int MaxResultLength = 400;

    /// <summary>Registers the <see cref="ToolCallCell"/> and <see cref="ToolGroupCell"/> renderers.</summary>
    /// <param name="renderers">The renderers to add to.</param>
    /// <returns><paramref name="renderers"/>.</returns>
    public static TranscriptRenderers AddAgentCells(this TranscriptRenderers renderers)
    {
        ArgumentNullException.ThrowIfNull(renderers);
        return renderers
            .Add<ToolCallCell>(context => Indent(RenderCall(context.Cell.Call, context.Theme), context.Indent))
            .Add<ToolGroupCell>(RenderGroup);
    }

    private static IComponent RenderGroup(TranscriptRenderContext<ToolGroupCell> context)
    {
        var group = context.Cell.Group;
        if (group.Tools.Count == 1)
            return Indent(RenderCall(group.Tools[0], context.Theme), context.Indent);
        var theme = context.Theme;
        var style = group.Status switch
        {
            ThreadToolGroupStatus.Completed => theme.Success,
            ThreadToolGroupStatus.Failed => theme.Error,
            ThreadToolGroupStatus.Cancelled => theme.Warning,
            _ => theme.Accent
        };
        var body = new Stack(Orientation.Vertical)
            .Add(new Text($"• {group.Label}", style))
            .Add(TranscriptRendering.Prefix(new Text(group.Summary, theme.Border), "└ ", "  "));
        if (context.Cell.Expanded || group.OpenByDefault)
        {
            foreach (var tool in group.Tools)
                body.Add(TranscriptRendering.Prefix(RenderCall(tool, theme), "  ", "  "));
        }
        return Indent(body, context.Indent);
    }

    private static IComponent RenderCall(ToolCall call, Theme theme)
    {
        var style = call.Status switch
        {
            ToolCallStatus.Completed => theme.Success,
            ToolCallStatus.Failed => theme.Error,
            ToolCallStatus.Cancelled => theme.Warning,
            _ => theme.Accent
        };
        var body = new Stack(Orientation.Vertical)
            .Add(new Text($"• {call.Name}", style))
            .Add(TranscriptRendering.Prefix(new Text(Summary(call), theme.Border), "└ ", "  "));
        if (ResultText(call) is { Length: > 0 } result)
            body.Add(TranscriptRendering.Prefix(new Text(result, call.Status == ToolCallStatus.Failed ? theme.Error : theme.Text), "│ ", "│ "));
        return body;
    }

    private static IComponent Indent(IComponent body, string indent)
        => indent.Length == 0 ? body : TranscriptRendering.Prefix(body, indent, indent);

    private static string Summary(ToolCall call)
    {
        var arguments = call.Arguments.IsValidJson ? call.Arguments.Root.ToString() : call.Arguments.RawJson;
        if (IsQuestionCall(call) && Questions(call) is { Length: > 0 } questions)
            arguments = string.Join(" · ", questions.Select(static question => question.Text));
        var status = call.Status switch
        {
            ToolCallStatus.Pending or ToolCallStatus.Executing => "running",
            ToolCallStatus.Completed => "done",
            ToolCallStatus.Failed => "failed",
            _ => "cancelled"
        };
        return string.IsNullOrWhiteSpace(arguments) ? status : $"{Truncate(arguments, MaxArgumentsLength)} · {status}";
    }

    private static string? ResultText(ToolCall call)
    {
        if (IsQuestionCall(call) && QuestionAnswers(call) is { } answers)
            return Truncate(answers, MaxResultLength);
        if (!string.IsNullOrWhiteSpace(call.ResultText))
            return Truncate(call.ResultText, MaxResultLength);
        if (call.Result?.Json is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } json)
            return Truncate(json.GetRawText(), MaxResultLength);
        return call.Status == ToolCallStatus.Failed && call.Error is { } error ? Truncate(error, MaxResultLength) : null;
    }

    // The AskUser tool call: its arguments are the questions and its result is the answer event as JSON; both read as text.
    private static bool IsQuestionCall(ToolCall call) => call.Name == "AskUser";

    private static AgentQuestion[]? Questions(ToolCall call)
    {
        try
        {
            if (!call.Arguments.IsValidJson)
                return null;
            using var document = JsonDocument.Parse(call.Arguments.RawJson);
            return document.RootElement.TryGetProperty("questions", out var questions)
                ? questions.Deserialize<AgentQuestion[]>(JsonSerializerOptions.Web)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? QuestionAnswers(ToolCall call)
    {
        if (string.IsNullOrWhiteSpace(call.ResultText))
            return null;
        try
        {
            using var document = JsonDocument.Parse(call.ResultText);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var outcome = root.TryGetProperty("outcome", out var value) ? value.GetString() : null;
            if (!string.Equals(outcome, "Answered", StringComparison.OrdinalIgnoreCase))
                return outcome?.ToLowerInvariant();
            var asked = Questions(call) ?? [];
            var lines = new List<string>();
            foreach (var element in root.TryGetProperty("answers", out var answers) && answers.ValueKind == JsonValueKind.Array ? answers.EnumerateArray() : default)
            {
                var answer = element.Deserialize<QuestionAnswer>(JsonSerializerOptions.Web);
                if (answer is null)
                    continue;
                var question = asked.FirstOrDefault(candidate => candidate.Id == answer.QuestionId);
                lines.Add(question is null ? RequestText.Answer(new AgentQuestion(answer.QuestionId, answer.QuestionId), answer)
                    : $"{question.Text} → {RequestText.Answer(question, answer)}");
            }
            return string.Join(" · ", lines);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string value, int maximum)
    {
        var line = value.ReplaceLineEndings(" ");
        return line.Length <= maximum ? line : line[..(maximum - 1)] + "…";
    }
}
