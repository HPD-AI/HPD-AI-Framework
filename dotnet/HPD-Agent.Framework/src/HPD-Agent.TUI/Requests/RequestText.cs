using System.Text;
using System.Text.Json;
using HPD.Agent.Permissions;

namespace HPD.Agent.TUI;

/// <summary>The text of the built-in request dialogs.</summary>
internal static class RequestText
{
    private const int MaxArgumentsLength = 500;

    internal static string Permission(PermissionRequestEvent request)
    {
        var text = new StringBuilder(request.Reason ?? "Allow this?");
        var subject = request.FunctionName ?? request.Authority ?? request.PermissionDomain;
        text.Append('\n').Append(string.IsNullOrWhiteSpace(request.Action) ? subject : $"{subject} · {request.Action}");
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

    internal static string Question(AgentQuestion question, int index, int count)
    {
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(question.Header))
            text.Append(question.Header).Append('\n');
        text.Append(question.Text);
        if (count > 1)
            text.Append($" ({index + 1}/{count})");
        return text.ToString();
    }

    internal static string Option(AgentQuestion question, QuestionOption option)
    {
        var label = option.Id == question.RecommendedOptionId ? $"{option.Label} (recommended)" : option.Label;
        return string.IsNullOrWhiteSpace(option.Description) ? label : $"{label} — {option.Description}";
    }

    private static string Truncate(string value, int maximum)
        => value.Length <= maximum ? value : value[..(maximum - 1)] + "…";
}
