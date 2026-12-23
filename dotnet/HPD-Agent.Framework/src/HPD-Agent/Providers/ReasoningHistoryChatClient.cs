using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers;

/// <summary>
/// Leaves out of a request the thinking its provider cannot take back: all of it, or only what the provider did not sign
/// (<see cref="TextReasoningContent.ProtectedData"/>).
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ReasoningHistoryChatClient(IChatClient innerClient, bool keepSigned) : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        InnerClient.GetResponseAsync(Filter(messages), options, cancellationToken);

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        InnerClient.GetStreamingResponseAsync(Filter(messages), options, cancellationToken);

    private List<ChatMessage> Filter(IEnumerable<ChatMessage> messages)
    {
        var kept = new List<ChatMessage>();
        foreach (var message in messages)
        {
            if (!message.Contents.Any(Drops))
            {
                kept.Add(message);
                continue;
            }
            var contents = message.Contents.Where(content => !Drops(content)).ToList();
            if (contents.Count == 0)
                continue;
            var copy = message.Clone();
            copy.Contents = contents;
            kept.Add(copy);
        }
        return kept;
    }

    private bool Drops(AIContent content) =>
        content is TextReasoningContent thinking && !(keepSigned && !string.IsNullOrEmpty(thinking.ProtectedData));
}
