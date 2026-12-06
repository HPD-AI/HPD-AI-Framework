using System.Text;
using HPD.Agent.Channels;

namespace HPD.Agent.Bots;

/// <summary>
/// The plain-text messages the built-in adapters share: acknowledgements, refusals, turn endings, and requests shown
/// as text on a platform that has no answer controls for them.
/// </summary>
internal static class BotChannelText
{
    public const string NoReply = "(no reply)";

    public const string Joined = "Got it. I'm adding it to the current reply.";

    public const string Queued = "Got it. I'll answer after the current reply.";

    public const string Rejected = "I'm still answering the last message here. Send yours again when I'm done.";

    /// <summary>The reaction that acknowledges a message joined into, or queued behind, the running turn.</summary>
    public const string AcknowledgeReaction = "👀";

    /// <summary>What to add to a turn's text when it was stopped or failed; null when it succeeded.</summary>
    public static string? EndNote(BotTurnEnd end) => end.Outcome switch
    {
        ThreadExecutionOutcome.Cancelled => "(stopped)",
        ThreadExecutionOutcome.Failed => end.SafeCode is { } code
            ? $"Sorry, something went wrong ({code})."
            : "Sorry, something went wrong.",
        _ => null,
    };

    /// <summary>The acknowledgement of a joined or queued message, for a platform that answers with text.</summary>
    public static string Acknowledgement(AgentAdmission admission) =>
        admission is AgentAdmission.Queued ? Queued : Joined;

    /// <summary>
    /// A request as text that says it cannot be answered on <paramref name="platform"/>: its title, detail and questions.
    /// </summary>
    public static string Request(BotRequest request, string platform)
    {
        if (request.Prompt is not { } prompt)
            return $"The agent is waiting for an answer that can't be given from {platform}.";

        var text = new StringBuilder(prompt.Title);
        if (!string.IsNullOrWhiteSpace(prompt.Text))
            text.Append('\n').Append(prompt.Text);
        foreach (var question in prompt.Questions)
            text.Append("\n• ").Append(question.Text);
        if (request.IsFromInnerThread)
            text.Append("\n(Asked by a subagent.)");
        text.Append($"\nThe agent is waiting for an answer, which can't be given from {platform}.");
        return text.ToString();
    }

    /// <summary>Why a shown request closed: who answered, or that it expired or was cancelled.</summary>
    public static string Closed(BotRequestClosed closed) => closed.Reason switch
    {
        RequestClosedReason.Answered when closed.ResponderId is { } responder => $"Answered by {responder}.",
        RequestClosedReason.Answered => "Answered.",
        RequestClosedReason.Expired => "Expired without an answer.",
        RequestClosedReason.Cancelled => "Cancelled.",
        _ => "No longer needed.",
    };
}
