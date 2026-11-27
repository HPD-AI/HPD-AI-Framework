using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Uses Microsoft's distributed response cache while excluding requests whose response state is
/// owned by the provider.
/// </summary>
internal sealed class HpdDistributedCachingChatClient(
    IChatClient innerClient,
    Microsoft.Extensions.Caching.Distributed.IDistributedCache storage)
    : DistributedCachingChatClient(innerClient, storage)
{
    protected override bool EnableCaching(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options)
    {
        return options?.AllowBackgroundResponses != true &&
               options?.ContinuationToken is null &&
               base.EnableCaching(messages, options);
    }

    /// <summary>Keys responses by message content, excluding HPD message identities and metadata.</summary>
    /// <remarks>
    /// Messages committed to a thread carry per-message ids and HPD metadata, so two identical requests
    /// from different turns or sessions would otherwise never share a key.
    /// </remarks>
    protected override string GetCacheKey(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        params ReadOnlySpan<object?> additionalValues) =>
        base.GetCacheKey(
            messages.Select(static message => new ChatMessage(message.Role, message.Contents)
            {
                AuthorName = message.AuthorName
            }),
            options,
            additionalValues);
}
