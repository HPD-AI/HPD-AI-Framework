using HPD.Events;

namespace HPD.Agent.Channels;

/// <summary>
/// What to show for a request and how to answer it, so an adapter does not switch over request types.
/// </summary>
/// <param name="Title">A short title, such as the tool that asks for permission.</param>
/// <param name="Text">More detail, such as the reason; null when there is none.</param>
/// <param name="Choices">The choices to offer; answer one with <see cref="CreateChoiceResponse"/>.</param>
/// <param name="Questions">Questions to answer; answer them with <see cref="CreateAnswersResponse"/>.</param>
/// <param name="Answerable">
/// False when the channel cannot answer it, such as a client tool that only a named client runs. Show it, but do not
/// offer to answer.
/// </param>
public sealed record ChannelRequestPrompt(
    string Title,
    string? Text,
    IReadOnlyList<ChannelRequestChoice> Choices,
    IReadOnlyList<AgentQuestion> Questions,
    bool Answerable)
{
    /// <summary>Builds the response for a choice, by its <see cref="ChannelRequestChoice.Id"/>.</summary>
    public required Func<string, AgentEvent> CreateChoiceResponse { get; init; }

    /// <summary>Builds the response for answers to <see cref="Questions"/>; null when the request has none.</summary>
    public Func<IReadOnlyList<QuestionAnswer>, QuestionOutcome, AgentEvent>? CreateAnswersResponse { get; init; }
}

/// <summary>A request pending in a channel's conversation, from <see cref="AgentChannel.GetPendingRequests"/>.</summary>
/// <param name="RequestId">The request; answer it with <see cref="AgentChannel.RespondAsync"/>.</param>
/// <param name="Snapshot">The pending request: its event, its request session and where it was raised.</param>
/// <param name="Prompt">
/// What to show and how to answer, as in <see cref="ChannelOutput.Request"/>; null when no registered prompter knows
/// the request's type.
/// </param>
public sealed record ChannelPendingRequest(
    string RequestId,
    PendingRequestSnapshot Snapshot,
    ChannelRequestPrompt? Prompt);

/// <summary>One choice a request offers.</summary>
/// <param name="Id">The choice's ID, passed to <see cref="ChannelRequestPrompt.CreateChoiceResponse"/>.</param>
/// <param name="Label">What to show.</param>
/// <param name="Kind">Whether it approves, denies, or is something else.</param>
public sealed record ChannelRequestChoice(string Id, string Label, ChannelRequestChoiceKind Kind);

/// <summary>What a choice does, so an adapter can style it.</summary>
public enum ChannelRequestChoiceKind
{
    /// <summary>Approves the request.</summary>
    Approve,

    /// <summary>Denies the request.</summary>
    Deny,

    /// <summary>Anything else.</summary>
    Other
}

/// <summary>
/// Describes requests of the types it knows for channels. Core registers prompters for its own requests; packages add
/// theirs with <see cref="AgentRuntimeFeatureContext.AddRequestPrompt"/>.
/// </summary>
public interface IChannelRequestPrompter
{
    /// <summary>The prompt for <paramref name="request"/>; null when this prompter does not know its type.</summary>
    ChannelRequestPrompt? CreatePrompt(IAgentRequestEvent request);
}
