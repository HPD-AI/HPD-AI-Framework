#pragma warning disable SCME0001 // JsonPatch is how the SDK sends a field it has no property for.
#pragma warning disable OPENAI001 // The Responses client is evaluation-only in the OpenAI SDK; HPD ships it as the default chat API.
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace HPD.Agent.Providers.OpenAI;

/// <summary>Sends a thread's cache key as <c>prompt_cache_key</c>, on the SDK's Responses or chat completions client.</summary>
internal sealed class OpenAIPromptCacheKeyChatClient(IChatClient innerClient) : PromptCacheKeyChatClient(innerClient)
{
    private static ReadOnlySpan<byte> Field => "$.prompt_cache_key"u8;
    private readonly bool _chatCompletions = innerClient.GetService(typeof(ChatClient)) is not null;

    protected override object Apply(object? request, ChatOptions options, string key)
    {
        request ??= _chatCompletions ? new ChatCompletionOptions() : new CreateResponseOptions();
        if (request is ChatCompletionOptions completion)
        {
            // The SDK has no property for it here.
            if (!completion.Patch.Contains(Field))
                completion.Patch.Set(Field, key);
        }
        else if (request is CreateResponseOptions response)
            response.PromptCacheKey ??= key;
        return request;
    }
}
