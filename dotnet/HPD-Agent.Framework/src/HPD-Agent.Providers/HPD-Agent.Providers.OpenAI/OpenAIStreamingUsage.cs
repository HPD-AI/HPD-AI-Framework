#pragma warning disable OPENAI001 // The Responses client is evaluation-only in the OpenAI SDK; HPD ships it as the default chat API.
using HPD.Agent;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using OpenAI;

namespace HPD.Agent.Providers.OpenAI;

/// <summary>Streaming usage declarations for the Microsoft.Extensions.AI.OpenAI 11.1.0 chat clients HPD ships.</summary>
internal static class OpenAIStreamingUsage
{
    /// <summary>Builds the chat client stack the OpenAI and Azure OpenAI chat factories return.</summary>
    public static IChatClient CreateChatClient(
        OpenAIClient openAIClient, string modelName, OpenAIChatApi? chatApi, string providerKey, bool sendsCacheKey = true) =>
        new OpenAIRequestTokenCountingChatClient(chatApi == OpenAIChatApi.ChatCompletions
            ? new ImageToolResultChatClient(WithCacheKey(openAIClient.GetChatClient(modelName).AsIChatClient(), sendsCacheKey), supportsImages: false)
                .WithStreamingUsageSemantics(ChatCompletions(providerKey))
            : new ImageToolResultChatClient(new OpenAIToolStrictnessChatClient(new ReasoningHistoryChatClient(WithCacheKey(openAIClient.GetResponsesClient().AsIChatClient(modelName), sendsCacheKey), keepSigned: true)))
                .WithStreamingUsageSemantics(Responses(providerKey)));

    private static IChatClient WithCacheKey(IChatClient client, bool sends) => sends ? new OpenAIPromptCacheKeyChatClient(client) : client;

    /// <summary>
    /// <c>OpenAIResponsesChatClient.GetStreamingResponseAsync</c> creates a <c>UsageContent</c> only for
    /// <c>response.completed</c>, which ends the stream.
    /// </summary>
    public static ProviderStreamingUsageSemanticsDeclaration Responses(string providerKey) => new(
        ProviderClientFamily.Chat,
        UsageUpdateSemantics.FinalOnly,
        $"{providerKey}/Microsoft.Extensions.AI.OpenAI@11.1.0/OpenAIResponsesChatClient",
        "openai-responses-completed-usage");

    /// <summary>
    /// <c>OpenAIChatClient.GetStreamingResponseAsync</c> adds a <c>UsageContent</c> to every update whose
    /// <c>ChatTokenUsage</c> is set. The usage object holds the request's totals (OpenAI sends it once, on the last
    /// chunk, for <c>stream_options.include_usage</c>), so a later value replaces an earlier one. The chat-completions
    /// path is also pointed at OpenAI-compatible endpoints, which may repeat it.
    /// </summary>
    public static ProviderStreamingUsageSemanticsDeclaration ChatCompletions(string providerKey) => new(
        ProviderClientFamily.Chat,
        UsageUpdateSemantics.CumulativeSnapshot,
        $"{providerKey}/Microsoft.Extensions.AI.OpenAI@11.1.0/OpenAIChatClient",
        "openai-chat-completions-usage-chunk");
}
