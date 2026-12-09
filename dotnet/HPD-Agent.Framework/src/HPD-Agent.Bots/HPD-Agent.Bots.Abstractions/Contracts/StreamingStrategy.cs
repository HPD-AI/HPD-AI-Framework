namespace HPD.Agent.Bots;

/// <summary>
/// Controls how streamed agent output tokens are delivered to the platform.
/// </summary>
public enum StreamingStrategy
{
    /// <summary>
    /// Post a placeholder message immediately, then edit it in place as tokens arrive, at most once per
    /// <see cref="HpdStreamingAttribute.EditIntervalMs"/>. Default for most platforms (Slack, Telegram, Discord).
    /// </summary>
    PostAndEdit,

    /// <summary>
    /// Show nothing until a message completes, then post it whole.
    /// Used for platforms that don't support message editing or where editing is unreliable.
    /// </summary>
    BufferAndPost,

    /// <summary>
    /// Use the platform's native streaming API where the conversation allows it (e.g. Slack's <c>chat.startStream</c>
    /// in assistant threads), and post and edit elsewhere. Edits are throttled like <see cref="PostAndEdit"/>.
    /// </summary>
    Native,
}
