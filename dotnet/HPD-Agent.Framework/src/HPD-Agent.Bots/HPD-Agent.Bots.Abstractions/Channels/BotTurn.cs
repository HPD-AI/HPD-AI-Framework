using System.Text;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Channels;

namespace HPD.Agent.Bots;

/// <summary>
/// One turn of a conversation as a bot shows it: where it replies, the placeholder that carries its stop control,
/// and its messages. <see cref="BotChannels"/> creates it at <see cref="ChannelOutput.TurnStarted"/> and passes it to
/// every <see cref="IBotChannelRenderer"/> call of the turn.
/// </summary>
public sealed class BotTurn
{
    private readonly List<BotText> _messages = [];

    internal BotTurn(
        ChannelKey key,
        string threadExecutionId,
        string agentId,
        IReadOnlyList<AgentTurnInput> inputs,
        string? replyTarget,
        bool isLive,
        TimeSpan? editInterval)
    {
        Key = key;
        ThreadExecutionId = threadExecutionId;
        AgentId = agentId;
        Inputs = inputs;
        ReplyTarget = replyTarget;
        IsLive = isLive;
        Throttle = new BotStreamThrottle(editInterval);
    }

    /// <summary>The conversation.</summary>
    public ChannelKey Key { get; }

    /// <summary>The turn's execution; pass it to <see cref="BotChannels.InterruptAsync"/> from its stop control.</summary>
    public string ThreadExecutionId { get; }

    /// <summary>The agent that answers; empty when the turn was resumed from a checkpoint and its start was not read again.</summary>
    public string AgentId { get; internal set; }

    /// <summary>
    /// The inputs the turn answers, first one first. Empty for a turn no input started, such as a greeting or
    /// <see cref="AgentChannel.SayAsync"/>, and for a turn resumed from a checkpoint.
    /// </summary>
    public IReadOnlyList<AgentTurnInput> Inputs { get; internal set; }

    /// <summary>
    /// Where the turn replies: the reply target the adapter passed to <see cref="BotChannels.SendAsync"/> with the first
    /// input in <see cref="Inputs"/>. Null when that input is not known (a turn no input started, or an input sent
    /// before a restart that no checkpoint kept); the adapter then replies to the conversation itself.
    /// </summary>
    public string? ReplyTarget { get; internal set; }

    /// <summary>
    /// True when the turn started while the bot was reading live. False for a turn read back from history, such as one
    /// that ran while the bot was down: show its text, but post no placeholder or stop control for it.
    /// </summary>
    public bool IsLive { get; }

    /// <summary>
    /// The platform message posted when the turn started, which carries its stop control; null when none was posted.
    /// The first message of the turn reuses it (see <see cref="TakePlaceholder"/>). It is kept in the conversation's
    /// checkpoint, so a restarted bot finishes the same placeholder.
    /// </summary>
    public string? Placeholder { get; set; }

    /// <summary>True once a message took the <see cref="Placeholder"/>.</summary>
    public bool PlaceholderUsed { get; internal set; }

    /// <summary>The turn's messages so far, in order. Only messages with text are shown.</summary>
    public IReadOnlyList<BotText> Messages => _messages;

    /// <summary>
    /// The adapter's own state for the turn, such as whether it streams natively. Not kept across a restart; put what
    /// must survive in <see cref="Placeholder"/>.
    /// </summary>
    public object? State { get; set; }

    internal BotStreamThrottle Throttle { get; }

    // Cards that arrived while a message was streaming; posted after it completes.
    internal List<Cards.CardElement> PendingCards { get; } = [];

    // True while a message has started and not completed.
    internal bool IsStreaming => _messages.Exists(static message => !message.IsCompleted);

    // The platform message of a message that was being shown when the last checkpoint was written; the message is read
    // again from its start after a restart and continues in it.
    internal string? ResumedTextHandle { get; set; }

    /// <summary>
    /// The <see cref="Placeholder"/> for the first message that asks, then null: the first message edits the
    /// placeholder, and later messages post their own.
    /// </summary>
    public string? TakePlaceholder()
    {
        if (PlaceholderUsed || Placeholder is null)
            return null;
        PlaceholderUsed = true;
        return Placeholder;
    }

    internal BotText AddMessage(string messageId)
    {
        var text = new BotText(messageId) { Handle = ResumedTextHandle };
        ResumedTextHandle = null;
        _messages.Add(text);
        return text;
    }

    internal BotText? FindMessage(string messageId) =>
        _messages.FindLast(message => string.Equals(message.MessageId, messageId, StringComparison.Ordinal));
}

/// <summary>One assistant message of a <see cref="BotTurn"/>: its text so far and the platform message that shows it.</summary>
public sealed class BotText
{
    private readonly StringBuilder _text = new();

    internal BotText(string messageId) => MessageId = messageId;

    /// <summary>The message.</summary>
    public string MessageId { get; }

    /// <summary>The text so far; the whole text once <see cref="IsCompleted"/>, or the replacement after a replace.</summary>
    public string Text => _text.ToString();

    /// <summary>True once the message ended.</summary>
    public bool IsCompleted { get; internal set; }

    /// <summary>
    /// The platform message that shows it; null until the adapter posts one or takes the turn's placeholder. Set it in
    /// the first <see cref="IBotChannelRenderer.UpdateTextAsync"/> or <see cref="IBotChannelRenderer.CompleteTextAsync"/>.
    /// </summary>
    public string? Handle { get; set; }

    internal void Append(string text) => _text.Append(text);

    internal void Set(string text)
    {
        _text.Clear();
        _text.Append(text);
    }
}

/// <summary>How a turn ended.</summary>
/// <param name="Outcome">Succeeded, Cancelled (stopped or interrupted) or Failed.</param>
/// <param name="SafeCode">For a failed turn, the error's type, safe to show; never the error's message.</param>
public sealed record BotTurnEnd(ThreadExecutionOutcome Outcome, string? SafeCode = null);
