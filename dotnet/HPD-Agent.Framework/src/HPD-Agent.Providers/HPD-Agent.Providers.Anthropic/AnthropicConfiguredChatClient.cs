using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Anthropic;

internal sealed class AnthropicConfiguredChatClient(
    IChatClient innerClient,
    string defaultModelId,
    int defaultMaxTokens)
    : IChatClient
{
    public void Dispose() => innerClient.Dispose();

    public object? GetService(System.Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceKey is not null)
            return null;

        if (serviceType.IsInstanceOfType(this))
            return this;

        return innerClient.GetService(serviceType, serviceKey);
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var appliedOptions = ApplyOptions(options);
        return innerClient.GetResponseAsync(
            ApplyCachePolicy(messages, appliedOptions),
            appliedOptions,
            cancellationToken);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var appliedOptions = ApplyOptions(options);
        return innerClient.GetStreamingResponseAsync(
            ApplyCachePolicy(messages, appliedOptions),
            appliedOptions,
            cancellationToken);
    }

    private ChatOptions ApplyOptions(ChatOptions? options)
    {
        var merged = options?.Clone() ?? new ChatOptions();
        AnthropicChatRequestOptionKeys.ApplyRawRequestOptions(merged, defaultModelId, defaultMaxTokens);
        return merged;
    }

    /// <summary>
    /// Marks where the request can be read from the cache next time. The API caches nothing without marks. One goes at the end of
    /// the system prompt, which the tools come before, and one at the end of the conversation; the one before that is where the
    /// previous request ended, so it is found however much came after it. Four are allowed.
    /// </summary>
    private static IReadOnlyList<ChatMessage> ApplyCachePolicy(IEnumerable<ChatMessage> messages, ChatOptions options)
    {
        var result = messages.ToList();
        var policy = AnthropicChatRequestOptionKeys.GetCacheControl(options) ?? new AnthropicCacheControlConfig();
        // Marks the developer placed are a plan of their own.
        if (!policy.Enabled || result.Any(static message => message.Contents.Any(static content => content.AdditionalProperties?.ContainsKey("anthropic:cache_control") == true)))
            return result;
        policy.Validate();

        // The instructions cannot carry a mark. As the last system message they are sent in the same place.
        if (!string.IsNullOrEmpty(options.Instructions))
        {
            result.Insert(result.FindLastIndex(static message => message.Role == ChatRole.System) + 1, new ChatMessage(ChatRole.System, options.Instructions));
            options.Instructions = null;
        }
        Mark(result, result.FindLastIndex(static message => message.Role == ChatRole.System), policy.System);
        var last = result.FindLastIndex(IsInput);
        Mark(result, last, policy.Conversation);
        if (last > 0)
            Mark(result, result.FindLastIndex(last - 1, IsInput), policy.Conversation);
        return result;

        static bool IsInput(ChatMessage message) => message.Role == ChatRole.User || message.Role == ChatRole.Tool;
    }

    // On a copy: the messages are the agent's history.
    private static void Mark(List<ChatMessage> messages, int index, AnthropicCacheTtl ttl)
    {
        if (index < 0)
            return;
        var contents = messages[index].Contents.ToList();
        for (var i = contents.Count - 1; i >= 0; i--)
        {
            if (Copy(contents[i]) is not { } copy)
                continue;
            contents[i] = copy.WithCacheControl(ToAnthropicTtl(ttl));
            messages[index] = messages[index].Clone();
            messages[index].Contents = contents;
            return;
        }
    }

    // Null for content that cannot carry a mark. An empty text is refused with one.
    private static AIContent? Copy(AIContent content)
    {
        AIContent? copy = content switch
        {
            TextContent { Text.Length: > 0 } text => new TextContent(text.Text) { Annotations = text.Annotations },
            FunctionResultContent result => new FunctionResultContent(result.CallId, result.Result) { Exception = result.Exception },
            DataContent data => new DataContent(data.Uri, data.MediaType) { Name = data.Name },
            UriContent uri => new UriContent(uri.Uri, uri.MediaType),
            _ => null
        };
        if (copy is null)
            return null;
        copy.RawRepresentation = content.RawRepresentation;
        copy.AdditionalProperties = CloneAdditionalProperties(content.AdditionalProperties);
        return copy;
    }

    private static AdditionalPropertiesDictionary? CloneAdditionalProperties(
        AdditionalPropertiesDictionary? properties)
    {
        if (properties is null)
            return null;

        var clone = new AdditionalPropertiesDictionary();
        foreach (var property in properties)
        {
            clone[property.Key] = property.Value;
        }

        return clone;
    }

    private static Ttl ToAnthropicTtl(AnthropicCacheTtl ttl)
        => ttl switch
        {
            AnthropicCacheTtl.FiveMinutes => Ttl.Ttl5m,
            AnthropicCacheTtl.OneHour => Ttl.Ttl1h,
            _ => throw new ArgumentOutOfRangeException(nameof(ttl), ttl, null)
        };
}
