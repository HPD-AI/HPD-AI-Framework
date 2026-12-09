using HPD.Agent.ClientTools;
using HPD.Agent.Permissions;

namespace HPD.Agent.Channels;

/// <summary>
/// Prompts for the request types core raises: permissions, questions for the user, questions a subagent asks, and
/// client tools. Every runtime registers it first, so a package's prompter can describe these types its own way.
/// </summary>
internal sealed class CoreRequestPrompter : IChannelRequestPrompter
{
    private const string DiscussChoice = "discuss";
    private const string DismissChoice = "dismiss";
    private const string DeclineChoice = "decline";

    private static readonly ChannelRequestChoice[] QuestionChoices =
    [
        new(DiscussChoice, "Discuss in chat", ChannelRequestChoiceKind.Other),
        new(DismissChoice, "Dismiss without answering", ChannelRequestChoiceKind.Deny)
    ];

    /// <inheritdoc />
    public ChannelRequestPrompt? CreatePrompt(IAgentRequestEvent request) => request switch
    {
        PermissionRequestEvent permission => Permission(permission),
        UserQuestionRequestEvent question => Questions(
            "Question for you", question.RequestId, question.SourceName, question.Questions),
        ParentQuestionRequestEvent question => Questions(
            "Question from a subagent", question.RequestId, question.SourceName, question.Questions),
        ClientToolInvokeRequestEvent tool => ClientTool(tool),
        _ => null
    };

    private static ChannelRequestPrompt Permission(PermissionRequestEvent request)
    {
        var choices = request.Choices
            .Select(static choice => new ChannelRequestChoice(choice.Id, choice.Label, choice.Kind switch
            {
                PermissionDecisionKind.Allow => ChannelRequestChoiceKind.Approve,
                PermissionDecisionKind.Deny => ChannelRequestChoiceKind.Deny,
                _ => ChannelRequestChoiceKind.Other
            }))
            .ToArray();
        return new ChannelRequestPrompt(
            request.FunctionName ?? request.Action ?? request.Authority ?? request.PermissionDomain,
            request.Reason,
            choices,
            [],
            Answerable: true)
        {
            CreateChoiceResponse = choiceId =>
                new PermissionResponseEvent(request.PermissionId, request.SourceName, Known(choices, choiceId))
        };
    }

    private static ChannelRequestPrompt Questions(
        string title,
        string requestId,
        string sourceName,
        AgentQuestion[] questions) =>
        new(title, null, QuestionChoices, questions, Answerable: true)
        {
            CreateChoiceResponse = choiceId => new QuestionResponseEvent(
                requestId,
                sourceName,
                Known(QuestionChoices, choiceId) == DiscussChoice ? QuestionOutcome.Discuss : QuestionOutcome.Dismissed,
                []),
            CreateAnswersResponse = (answers, outcome) =>
                new QuestionResponseEvent(requestId, sourceName, outcome, [.. answers])
        };

    // A client tool that names its client can only be run by that client; any other can be declined.
    private static ChannelRequestPrompt ClientTool(ClientToolInvokeRequestEvent request)
    {
        var answerable = request.Target is not { } target ||
            (string.IsNullOrWhiteSpace(target.ResponderId) &&
             string.IsNullOrWhiteSpace(target.ResponderGroup) &&
             target.RequiredCapabilities.Count == 0);
        ChannelRequestChoice[] choices = answerable
            ? [new(DeclineChoice, "Decline", ChannelRequestChoiceKind.Deny)]
            : [];
        return new ChannelRequestPrompt(request.ToolName, request.Description, choices, [], answerable)
        {
            CreateChoiceResponse = choiceId =>
            {
                Known(choices, choiceId);
                return new ClientToolInvokeOutcomeEvent
                {
                    RequestId = request.RequestId,
                    Outcome = ClientToolInvokeOutcomeKind.Rejected,
                    ErrorMessage = $"The user declined to run client tool '{request.ToolName}'."
                };
            }
        };
    }

    private static string Known(IReadOnlyList<ChannelRequestChoice> choices, string choiceId)
    {
        ArgumentNullException.ThrowIfNull(choiceId);
        return choices.Any(choice => choice.Id == choiceId)
            ? choiceId
            : throw new ArgumentException(
                $"'{choiceId}' is not a choice of this request. Pass the Id of one of the prompt's Choices" +
                (choices.Count == 0 ? "; this request offers none." : $": {string.Join(", ", choices.Select(static c => c.Id))}."),
                nameof(choiceId));
    }
}
