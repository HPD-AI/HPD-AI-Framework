namespace HPD.Agent.Bots.Streaming;

/// <summary>
/// How an adapter shows streamed text, generated per adapter from <see cref="HpdStreamingAttribute"/> as named
/// options (the adapter's <see cref="HpdBotAttribute"/> name) and read by <see cref="BotChannels"/>.
/// </summary>
public sealed class BotStreamingOptions
{
    /// <summary>
    /// The least time between two edits of a streaming message: at most one edit per interval while text streams,
    /// and the whole text when the message completes. Null shows nothing until the message completes, for platforms
    /// that cannot edit a message. Default: 500 ms.
    /// </summary>
    public TimeSpan? EditInterval { get; set; } = TimeSpan.FromMilliseconds(500);
}
