using System.Runtime.CompilerServices;
using System.Text;
using GenerativeAI.Types;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.GoogleAI;

/// <summary>
/// Carries Gemini response continuation through Microsoft.Extensions.AI's continuation-token contract, so HPD's
/// model loop resumes an incomplete response as a separate, accounted request.
/// </summary>
/// <remarks>
/// <para>
/// Gemini ends a response that reaches the per-request token limit with <c>finishReason: CONTINUATION</c> and a
/// <c>continuationToken</c>; a request that repeats the prompt and history plus that token resumes it. The SDK's
/// automatic continuation is turned off in <see cref="GoogleAIProvider.CreateChatClient"/> (it would hide extra
/// requests inside one stream, whose usage restarts per request), and its chat adapter neither reports the token nor
/// accepts one, so this client does both:
/// </para>
/// <list type="bullet">
/// <item>Incoming: a chunk whose first candidate has a <c>continuationToken</c> sets
/// <see cref="ChatResponseUpdate.ContinuationToken"/>. A finished response's last chunk has none, so a stream whose
/// last update still carries a token is incomplete.</item>
/// <item>Outgoing: <see cref="ChatOptions.ContinuationToken"/> is added to the request body as
/// <c>continuationToken</c> by <see cref="GoogleImageToolResultPlatformAdapter"/>, the only place the SDK lets HPD
/// change the request.</item>
/// </list>
/// <para>The token's bytes are the UTF-8 encoding of Gemini's opaque token string.</para>
/// </remarks>
internal sealed class GoogleContinuationChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    private static readonly AsyncLocal<string?> PendingToken = new();

    /// <summary>The continuation token of the request being sent on this async flow, if any.</summary>
    internal static string? CurrentRequestToken => PendingToken.Value;

    /// <summary>The most follow-up requests one non-streaming call makes (the SDK's former default).</summary>
    internal const int MaxNonStreamingHops = ModelContinuationPolicy.DefaultMaxHops;

    /// <inheritdoc />
    /// <remarks>
    /// HPD's model loop resumes streamed responses. Non-streaming callers (compaction, decisions, tools) get one
    /// complete response, as they did when the SDK resumed it: each hop is requested here, its messages are appended
    /// and its usage is added, because every hop is a separately billed request. A response still incomplete after
    /// <see cref="MaxNonStreamingHops"/> keeps its <see cref="ChatResponse.ContinuationToken"/>.
    /// </remarks>
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();
        var response = await SendAsync(messageList, options, cancellationToken).ConfigureAwait(false);
        for (var hop = 0; response.ContinuationToken is { } token && hop < MaxNonStreamingHops; hop++)
        {
            var hopOptions = options?.Clone() ?? new ChatOptions();
            hopOptions.ContinuationToken = token;
            var next = await SendAsync(messageList, hopOptions, cancellationToken).ConfigureAwait(false);
            foreach (var message in next.Messages)
                response.Messages.Add(message);
            if (next.Usage is { } usage)
                (response.Usage ??= new UsageDetails()).Add(usage);
            response.FinishReason = next.FinishReason;
            response.ContinuationToken = next.ContinuationToken;
            response.RawRepresentation = next.RawRepresentation;
        }
        return response;
    }

    private async Task<ChatResponse> SendAsync(
        IList<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
    {
        var previous = PendingToken.Value;
        PendingToken.Value = Decode(options?.ContinuationToken);
        try
        {
            var response = await InnerClient.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            response.ContinuationToken = response.RawRepresentation is GenerateContentResponse raw && TokenOf(raw) is { } token
                ? Encode(token)
                : null;
            return response;
        }
        finally
        {
            PendingToken.Value = previous;
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The SDK builds and sends the HTTP request on the first MoveNextAsync, which runs on this flow.
        PendingToken.Value = Decode(options?.ContinuationToken);
        await foreach (var update in InnerClient.GetStreamingResponseAsync(messages, options, cancellationToken)
            .ConfigureAwait(false))
        {
            if (update.RawRepresentation is GenerateContentResponse raw && TokenOf(raw) is { } token)
                update.ContinuationToken = Encode(token);
            yield return update;
        }
    }

    private static string? TokenOf(GenerateContentResponse response) =>
        response.Candidates is { Length: > 0 } candidates &&
        !string.IsNullOrEmpty(candidates[0].ContinuationToken) &&
        candidates[0].FinishReason is null or FinishReason.CONTINUATION
            ? candidates[0].ContinuationToken
            : null;

    internal static ResponseContinuationToken Encode(string token) =>
        ResponseContinuationToken.FromBytes(Encoding.UTF8.GetBytes(token));

    internal static string? Decode(ResponseContinuationToken? token) =>
        token is null ? null : Encoding.UTF8.GetString(token.ToBytes().Span);
}
