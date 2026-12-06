using HPD.Agent.Bots.Cards;
using HPD.Agent.Channels;

namespace HPD.Agent.Bots;

/// <summary>
/// The platform side of a bot: how a conversation's output looks on the platform. <see cref="BotChannels"/> reads each
/// conversation's channel output and calls these methods in order, one at a time per conversation, so an
/// implementation keeps no locks. Everything else (the reply target, turn and message state, edit throttling,
/// checkpoints, answering requests) is done by <see cref="BotChannels"/>.
/// </summary>
/// <remarks>
/// <para>An exception from a method is logged and the conversation goes on, so a failed platform call loses one
/// update, not the conversation.</para>
/// <para>A turn read back from history (<see cref="BotTurn.IsLive"/> false), such as one that ran while the bot was
/// down, gets <see cref="StartTurnAsync"/>, <see cref="CompleteTextAsync"/> for each message with text, and
/// <see cref="FinishTurnAsync"/>, but no <see cref="UpdateTextAsync"/>.</para>
/// </remarks>
public interface IBotChannelRenderer
{
    /// <summary>
    /// A turn started. For a live turn, post a placeholder with a stop control (a button whose click calls
    /// <see cref="BotChannels.InterruptAsync"/> with <see cref="BotTurn.ThreadExecutionId"/>) and set
    /// <see cref="BotTurn.Placeholder"/>, or show a typing indicator. A turn resumed after a restart keeps its
    /// <see cref="BotTurn.Placeholder"/> and is not started again.
    /// </summary>
    ValueTask StartTurnAsync(BotTurn turn, CancellationToken cancellationToken);

    /// <summary>
    /// More text of a message, throttled to <see cref="Streaming.BotStreamingOptions.EditInterval"/>. Show
    /// <see cref="BotText.Text"/>: on the first call post a message, or take the placeholder with
    /// <see cref="BotTurn.TakePlaceholder"/>, and set <see cref="BotText.Handle"/>; then edit it.
    /// </summary>
    ValueTask UpdateTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken);

    /// <summary>
    /// A message completed with its whole <see cref="BotText.Text"/>, which is never empty. Show it as the final text,
    /// posting it first when <see cref="BotText.Handle"/> is null. Called again with the new text when the message is
    /// replaced later, such as by a redaction.
    /// </summary>
    ValueTask CompleteTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken);

    /// <summary>
    /// The turn ended. Remove its stop control, and when the placeholder was never used for text, show that there is
    /// no reply, that the turn was stopped, or that it failed.
    /// </summary>
    ValueTask FinishTurnAsync(BotTurn turn, BotTurnEnd end, CancellationToken cancellationToken);

    /// <summary>
    /// A card from a <see cref="CardContentEvent"/>. Post it as a new message: it comes after the text of the message
    /// that was streaming when it arrived, never over it.
    /// </summary>
    /// <param name="key">The conversation.</param>
    /// <param name="turn">The turn it belongs to; null for a card outside a turn.</param>
    /// <param name="card">The card.</param>
    /// <param name="cancellationToken">Stops the call.</param>
    ValueTask PostCardAsync(ChannelKey key, BotTurn? turn, CardElement card, CancellationToken cancellationToken);

    /// <summary>
    /// A request waits for an answer, such as a permission or a question. Show
    /// <see cref="BotRequest.Prompt"/>; a choice the user picks is answered with <see cref="BotChannels.RespondAsync"/>,
    /// and answers to its questions with <see cref="BotChannels.AnswerAsync"/>. Show a request with no prompt, or one
    /// that is not answerable, without answer controls.
    /// </summary>
    /// <returns>The platform message that shows it, passed back in <see cref="BotRequestClosed.Handle"/>; null when none was posted.</returns>
    /// <remarks>An adapter class marks the method that renders requests with <see cref="HpdPermissionHandlerAttribute"/>; the generator implements this member with it.</remarks>
    ValueTask<string?> RenderRequestAsync(BotRequest request, CancellationToken cancellationToken);

    /// <summary>A shown request closed: it was answered here or elsewhere, expired or was cancelled. Remove its answer controls.</summary>
    ValueTask CloseRequestAsync(BotRequestClosed closed, CancellationToken cancellationToken);

    /// <summary>
    /// A message was admitted into a turn already running (<see cref="AgentAdmission.Joined"/>), or waits for it
    /// (<see cref="AgentAdmission.Queued"/>). It gets no reply of its own: acknowledge it, such as with a reaction. A
    /// queued message's turn shows it in <see cref="BotTurn.Inputs"/> when it starts.
    /// </summary>
    ValueTask AcknowledgeAsync(BotInbound inbound, AgentAdmission admission, CancellationToken cancellationToken);

    /// <summary>A message was refused because the agent is busy and the conversation does not join or queue: tell its sender.</summary>
    ValueTask RenderRejectedAsync(BotInbound inbound, AgentAdmission.Rejected rejected, CancellationToken cancellationToken);
}

/// <summary>A message the adapter sent to a conversation, passed back to acknowledge or refuse it.</summary>
/// <param name="Key">The conversation.</param>
/// <param name="Input">The input as sent.</param>
/// <param name="ReplyTarget">The reply target the adapter passed with it.</param>
public sealed record BotInbound(ChannelKey Key, ChannelInput Input, string? ReplyTarget);

/// <summary>A request to show, from <see cref="ChannelOutput.Request"/> or from the requests pending when a conversation resumes.</summary>
/// <param name="Key">The conversation.</param>
/// <param name="RequestId">The request; answer it with <see cref="BotChannels.RespondAsync"/> or <see cref="BotChannels.AnswerAsync"/>.</param>
/// <param name="Prompt">What to show and which choices to offer; null when no prompter knows the request.</param>
/// <param name="Event">The request event.</param>
/// <param name="IsFromInnerThread">True when a subagent or workflow node raised it rather than the conversation's agent.</param>
/// <param name="Turn">The conversation's turn it belongs to; null when none runs.</param>
public sealed record BotRequest(
    ChannelKey Key,
    string RequestId,
    ChannelRequestPrompt? Prompt,
    AgentEvent Event,
    bool IsFromInnerThread,
    BotTurn? Turn)
{
    /// <summary>Where to show it: the turn's <see cref="BotTurn.ReplyTarget"/>.</summary>
    public string? ReplyTarget => Turn?.ReplyTarget;
}

/// <summary>A shown request that closed.</summary>
/// <param name="Key">The conversation.</param>
/// <param name="RequestId">The request.</param>
/// <param name="Handle">The platform message <see cref="IBotChannelRenderer.RenderRequestAsync"/> returned.</param>
/// <param name="ReplyTarget">Where it was shown.</param>
/// <param name="Reason">Why it closed.</param>
/// <param name="ResponderId">Who answered it, when it was answered and that is known.</param>
public sealed record BotRequestClosed(
    ChannelKey Key,
    string RequestId,
    string Handle,
    string? ReplyTarget,
    RequestClosedReason Reason,
    string? ResponderId);
