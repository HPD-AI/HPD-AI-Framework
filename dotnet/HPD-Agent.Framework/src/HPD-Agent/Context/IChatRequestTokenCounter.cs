using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The normalized request a counter is asked to size: what the chat client will send, after middleware has selected the
/// active messages, instructions and tools (proposals 028 section 4 and 059, Token counter).
/// </summary>
/// <param name="ModelId">The model the request asks for. A client serves many models, so a counter must check this and
/// return null for a model it cannot count exactly.</param>
/// <param name="ProviderKey">The provider the request goes to; null when unknown.</param>
/// <param name="Messages">The messages the request sends, in order. Measuring a tail passes only the tail messages.</param>
/// <param name="Instructions">The system instructions, or null when this snapshot does not include them.</param>
/// <param name="Tools">The tool declarations, or null when this snapshot does not include them.</param>
public sealed record ChatRequestSnapshot(
    string ModelId,
    string? ProviderKey,
    IReadOnlyList<ChatMessage> Messages,
    string? Instructions = null,
    IReadOnlyList<AITool>? Tools = null);

/// <summary>An exact local token count for a <see cref="ChatRequestSnapshot"/>.</summary>
/// <param name="Tokens">The number of input tokens the request occupies. Never negative.</param>
public sealed record RequestTokenCount(long Tokens);

/// <summary>
/// Counts the tokens of a chat request exactly and locally, for the model the request names.
/// </summary>
/// <remarks>
/// <para>
/// Microsoft.Extensions.AI has no counting contract, so this one is HPD's. A provider package makes it reachable by
/// answering it from its chat client, so the counter comes from the same client that sends the request and cannot
/// disagree with it:
/// </para>
/// <code>
/// public override object? GetService(Type serviceType, object? serviceKey = null) =>
///     serviceType == typeof(IChatRequestTokenCounter) ? _counter
///     : base.GetService(serviceType, serviceKey);
/// </code>
/// <para>
/// Implementations must count locally (a tokenizer, never a network call), must be thread-safe, and should return
/// null for any model they cannot count exactly; HPD then uses its estimator. Throwing is tolerated (HPD falls back and
/// records a diagnostic) but null is the contract for "cannot count". Counts are used for context measurement only,
/// never to bill or enforce spending.
/// </para>
/// </remarks>
public interface IChatRequestTokenCounter
{
    /// <summary>
    /// Identifies the counter and its version, for example <c>"acme-tokenizer/v3"</c>. It is recorded in measurements so
    /// that numbers from different tokenizers are never mixed.
    /// </summary>
    string CounterId { get; }

    /// <summary>Counts <paramref name="request"/>, or returns null when this counter cannot count its model exactly.</summary>
    ValueTask<RequestTokenCount?> CountAsync(ChatRequestSnapshot request, CancellationToken cancellationToken = default);
}

/// <summary>Reaches the <see cref="IChatRequestTokenCounter"/> of a chat client.</summary>
public static class ChatRequestTokenCounterExtensions
{
    /// <summary>
    /// The counter the client (or any client it delegates to that forwards <c>GetService</c>) exposes, or null when
    /// there is none. A client whose <c>GetService</c> throws is treated as having none.
    /// </summary>
    public static IChatRequestTokenCounter? GetRequestTokenCounter(this IChatClient? client)
    {
        if (client is null)
            return null;
        try
        {
            return client.GetService(typeof(IChatRequestTokenCounter)) as IChatRequestTokenCounter;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}
