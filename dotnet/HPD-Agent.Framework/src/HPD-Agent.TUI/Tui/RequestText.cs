using System.Text;
using System.Text.Json;
using HPD.Agent.ClientTools;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.TUI;

/// <summary>The text of the built-in request dialogs and of the transcript's request markers.</summary>
public static class RequestText
{
    private const int MaxArgumentsLength = 500;
    private const int MaxMarkerLength = 300;

    /// <summary>The text of a permission dialog: the reason, the function, the target and the risk.</summary>
    /// <param name="request">The permission.</param>
    public static string Permission(PermissionRequestEvent request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = new StringBuilder(request.Reason ?? "Allow this?");
        text.Append('\n').Append(Subject(request));
        if (request.PermissionResource is { } resource)
            text.Append("\nTarget: ").Append(resource.DisplayName);
        else if (request.Arguments is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } arguments)
            text.Append("\nArguments: ").Append(Truncate(arguments.GetRawText(), MaxArgumentsLength));
        if (request.Risk is { } risk)
            text.Append("\nRisk: ").Append(risk);
        if (request.PersistenceUnavailableReason is { } unavailable)
            text.Append("\nA lasting approval is not available: ").Append(unavailable).Append('.');
        return text.ToString();
    }

    /// <summary>The text of one question's dialog.</summary>
    /// <param name="question">The question.</param>
    /// <param name="index">Its position, from 0.</param>
    /// <param name="count">How many questions the request asks.</param>
    public static string Question(AgentQuestion question, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(question);
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(question.Header))
            text.Append(question.Header).Append('\n');
        text.Append(question.Text);
        if (count > 1)
            text.Append($" ({index + 1}/{count})");
        return text.ToString();
    }

    /// <summary>The label of a question's option: "(recommended)" marked, and its description after it.</summary>
    /// <param name="question">The question.</param>
    /// <param name="option">The option.</param>
    public static string Option(AgentQuestion question, QuestionOption option)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(option);
        var label = option.Id == question.RecommendedOptionId ? $"{option.Label} (recommended)" : option.Label;
        return string.IsNullOrWhiteSpace(option.Description) ? label : $"{label} — {option.Description}";
    }

    /// <summary>
    /// A request as the transcript shows it: what it asks while it waits, and how it was answered or why it ended once
    /// it no longer waits. Answers read as text: a permission's choice, a question's picked options and typed text.
    /// </summary>
    /// <param name="request">The request.</param>
    public static string Marker(RuntimeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = request.Status switch
        {
            RuntimeRequestStatus.Pending => "Waiting · " + request.Summary,
            RuntimeRequestStatus.Answered => Answered(request),
            RuntimeRequestStatus.Terminated => request.Termination?.Reason is { Length: > 0 } reason
                ? $"{request.Summary} · ended: {reason}"
                : $"{request.Summary} · ended",
            _ => $"{request.Summary} · no longer waiting"
        };
        return Truncate(text.ReplaceLineEndings(" "), MaxMarkerLength);
    }

    /// <summary>A question's answer as text: the picked options' labels, then any typed text.</summary>
    /// <param name="question">The question.</param>
    /// <param name="answer">The answer.</param>
    public static string Answer(AgentQuestion question, QuestionAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(answer);
        var parts = new List<string>();
        foreach (var id in answer.SelectedOptionIds ?? [])
            parts.Add(question.Options?.FirstOrDefault(option => option.Id == id)?.Label ?? id);
        if (!string.IsNullOrWhiteSpace(answer.CustomText))
            parts.Add(answer.CustomText);
        return parts.Count == 0 ? "(no answer)" : string.Join(", ", parts);
    }

    private static string Answered(RuntimeRequest request)
    {
        switch (request)
        {
            case PermissionRuntimeRequest permission when request.Response is PermissionResponseEvent response:
            {
                var choice = permission.Request.Choices.FirstOrDefault(candidate => candidate.Id == response.ChoiceId);
                var text = $"{Subject(permission.Request)}: {choice?.Label ?? response.ChoiceId}";
                return string.IsNullOrWhiteSpace(response.Feedback) ? text : $"{text} · {response.Feedback}";
            }
            case QuestionRuntimeRequest question when request.Response is QuestionResponseEvent response:
            {
                if (response.Outcome != QuestionOutcome.Answered)
                    return $"{request.Summary} · {response.Outcome.ToString().ToLowerInvariant()}";
                var answers = new List<string>();
                foreach (var answer in response.Answers ?? [])
                {
                    var asked = question.Questions.FirstOrDefault(candidate => candidate.Id == answer.QuestionId);
                    answers.Add(asked is null ? answer.CustomText ?? string.Empty : $"{asked.Text} → {Answer(asked, answer)}");
                }
                return string.Join(" · ", answers);
            }
            case ClientToolRuntimeRequest clientTool when request.Response is ClientToolInvokeOutcomeEvent outcome:
                return string.IsNullOrWhiteSpace(outcome.ErrorMessage)
                    ? $"Client tool {clientTool.Request.ToolName}: {outcome.Outcome.ToString().ToLowerInvariant()}"
                    : $"Client tool {clientTool.Request.ToolName}: {outcome.Outcome.ToString().ToLowerInvariant()} · {outcome.ErrorMessage}";
            default:
                return $"{request.Summary} · answered";
        }
    }

    private static string Subject(PermissionRequestEvent request)
    {
        var subject = request.FunctionName ?? request.Authority ?? request.PermissionDomain;
        return string.IsNullOrWhiteSpace(request.Action) ? subject : $"{subject} · {request.Action}";
    }

    private static string Truncate(string value, int maximum)
        => value.Length <= maximum ? value : value[..(maximum - 1)] + "…";
}
