namespace HPD.Agent.Bots;

/// <summary>
/// Declares how an <see cref="HpdBotAttribute"/> adapter shows streamed text. The generated <c>AddXxxBot</c>
/// registers it as the adapter's <see cref="Streaming.BotStreamingOptions"/>, named by the adapter's name:
/// <see cref="StreamingStrategy.BufferAndPost"/> sets no <see cref="Streaming.BotStreamingOptions.EditInterval"/>, and
/// the other strategies set it to <see cref="EditIntervalMs"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class HpdStreamingAttribute(StreamingStrategy strategy) : Attribute
{
    /// <summary>How streamed agent output is sent to the platform.</summary>
    public StreamingStrategy Strategy => strategy;

    /// <summary>
    /// For <see cref="StreamingStrategy.PostAndEdit"/> and <see cref="StreamingStrategy.Native"/>: the least
    /// milliseconds between two edits of a streaming message (<c>chat.update</c> or its equivalent), so a stream stays
    /// within the platform's rate limits. Edits are throttled, not debounced: a steady stream is shown at this
    /// interval. Default: 500 ms.
    /// </summary>
    public int EditIntervalMs { get; init; } = 500;
}
