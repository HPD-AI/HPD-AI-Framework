using System.Diagnostics.CodeAnalysis;

namespace HPD.Agent.Voice;

/// <summary>
/// What the caller heard of the agent's spoken messages, as tools and middleware reach it:
/// <c>context.Channel?.GetCapability&lt;IPlaybackTracker&gt;()</c>. Heard-text truncation reads it after a reply is cut
/// short, and a tool can ask it what the caller heard.
/// </summary>
/// <remarks>
/// Voice adds it to the call's channel while the call's speech output runs. It knows the messages of the current call
/// only.
/// </remarks>
public interface IPlaybackTracker
{
    /// <summary>The id of the assistant message being played now, or null when nothing plays.</summary>
    string? PlayingMessageId { get; }

    /// <summary>What the caller heard of the message <paramref name="messageId"/>, when it was spoken on this call.</summary>
    bool TryGetHeard(string messageId, [NotNullWhen(true)] out HeardText? heard);
}

/// <summary>The part of a spoken message the caller heard.</summary>
/// <param name="MessageId">The assistant message.</param>
/// <param name="Text">The text heard, from the start of the message.</param>
/// <param name="Complete">True when the whole message was played.</param>
/// <param name="Played">How long it played.</param>
public sealed record HeardText(string MessageId, string Text, bool Complete, TimeSpan Played);
