using System.Runtime.CompilerServices;
using GenerativeAI.Types;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.GoogleAI;

/// <summary>
/// Gives every Gemini function call its own call ID, and maps tool results back to the tool name Gemini expects.
/// </summary>
/// <remarks>
/// <para>
/// The SDK's chat adapter (<c>Google_GenerativeAI.Microsoft</c> 4.2.0, <c>MicrosoftExtensions.ToAiContents</c>) uses the
/// function <em>name</em> as the <see cref="FunctionCallContent.CallId"/> and ignores Gemini's <c>functionCall.id</c>.
/// Several calls to one tool in a response then share an ID, which HPD's tool loop (and any caller that pairs calls with
/// results by ID) cannot tell apart. Going back, the SDK sends each <see cref="FunctionResultContent"/> as a
/// <c>functionResponse</c> whose <c>name</c> is the result's <see cref="FunctionResultContent.CallId"/>, so it relies on
/// the ID being the tool name.
/// </para>
/// <para>
/// Incoming, each call gets Gemini's <c>functionCall.id</c> when the response has one, else a generated ID. Outgoing, a
/// copy of the history replaces each result's call ID with the name of the call it answers, found in the same history.
/// Gemini matches same-name responses to calls by their order, which HPD keeps.
/// </para>
/// </remarks>
internal sealed class GoogleCallIdChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await InnerClient.GetResponseAsync(ToProviderHistory(messages), options, cancellationToken)
            .ConfigureAwait(false);
        var ids = new CallIds(response.RawRepresentation as GenerateContentResponse);
        foreach (var message in response.Messages)
            ids.Assign(message.Contents);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in InnerClient.GetStreamingResponseAsync(ToProviderHistory(messages), options, cancellationToken)
            .ConfigureAwait(false))
        {
            new CallIds(update.RawRepresentation as GenerateContentResponse).Assign(update.Contents);
            yield return update;
        }
    }

    /// <summary>The history with each tool result's call ID replaced by the name of the call it answers.</summary>
    internal static IEnumerable<ChatMessage> ToProviderHistory(IEnumerable<ChatMessage> messages)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        Dictionary<string, string>? names = null;
        foreach (var call in list.SelectMany(static message => message.Contents).OfType<FunctionCallContent>())
            (names ??= new(StringComparer.Ordinal))[call.CallId] = call.Name;
        if (names is null)
            return list;

        var rewritten = new List<ChatMessage>(list.Count);
        foreach (var message in list)
        {
            if (!message.Contents.OfType<FunctionResultContent>().Any(result => names.TryGetValue(result.CallId, out var name) && name != result.CallId))
            {
                rewritten.Add(message);
                continue;
            }
            var copy = message.Clone();
            copy.Contents = [.. message.Contents.Select(content =>
                content is FunctionResultContent result && names.TryGetValue(result.CallId, out var name) && name != result.CallId
                    ? new FunctionResultContent(name, result.Result)
                    {
                        Exception = result.Exception,
                        AdditionalProperties = result.AdditionalProperties,
                        RawRepresentation = result.RawRepresentation
                    }
                    : content)];
            rewritten.Add(copy);
        }
        return rewritten;
    }

    /// <summary>Gemini's own call IDs for a response's function-call parts, in part order.</summary>
    private sealed class CallIds(GenerateContentResponse? response)
    {
        private readonly string?[] _providerIds = response?.Candidates?
            .SelectMany(static candidate => candidate.Content?.Parts ?? [])
            .Where(static part => part.FunctionCall is not null)
            .Select(static part => part.FunctionCall!.Id)
            .ToArray() ?? [];
        private int _next;

        public void Assign(IList<AIContent> contents)
        {
            for (var index = 0; index < contents.Count; index++)
            {
                if (contents[index] is not FunctionCallContent call)
                    continue;
                var providerId = _next < _providerIds.Length ? _providerIds[_next] : null;
                _next++;
                contents[index] = new FunctionCallContent(
                    string.IsNullOrEmpty(providerId) ? $"{call.Name}_{Guid.NewGuid():N}" : providerId,
                    call.Name,
                    call.Arguments)
                {
                    Exception = call.Exception,
                    AdditionalProperties = call.AdditionalProperties,
                    RawRepresentation = call.RawRepresentation,
                    InformationalOnly = call.InformationalOnly
                };
            }
        }
    }
}
