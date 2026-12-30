using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers;

/// <summary>
/// Sends a thread's cache key with each of its requests, for a provider that keeps its cache on many machines and uses the key
/// to send a conversation back to the machine that has it. A key the developer sets on the provider's own request is kept.
/// </summary>
/// <remarks>The runtime makes a key only for a client that has this one in its stack.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class PromptCacheKeyChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    private const string OptionKey = "hpd.promptCacheKey";

    /// <summary>Puts the thread's key in the options when the client that will get them sends one.</summary>
    internal static void Set(ChatOptions options, IChatClient? client, string? sessionId, string? threadId)
    {
        if (threadId is null || client?.GetService(typeof(PromptCacheKeyChatClient)) is null)
            return;
        // A hash: the ids are the application's own and may say something about its user.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sessionId + "\n" + threadId));
        options.AdditionalProperties = options.AdditionalProperties?.Clone() ?? [];
        options.AdditionalProperties[OptionKey] = "hpd-" + Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        InnerClient.GetResponseAsync(messages, WithKey(options), cancellationToken);

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        InnerClient.GetStreamingResponseAsync(messages, WithKey(options), cancellationToken);

    /// <summary>The provider's own request with the key on it, unless it has one.</summary>
    /// <param name="request">The request the options' factory made, or null.</param>
    /// <param name="options">The options, for what a new request must have.</param>
    /// <param name="key">The thread's key.</param>
    protected abstract object Apply(object? request, ChatOptions options, string key);

    private ChatOptions? WithKey(ChatOptions? options)
    {
        if (options?.AdditionalProperties?.TryGetValue(OptionKey, out var value) != true || value is not string key)
            return options;
        var copy = options.Clone();
        // Ours, so not something the provider's client might pass on.
        copy.AdditionalProperties = options.AdditionalProperties.Clone();
        copy.AdditionalProperties.Remove(OptionKey);
        var factory = options.RawRepresentationFactory;
        copy.RawRepresentationFactory = client => Apply(factory?.Invoke(client), copy, key);
        return copy;
    }
}
