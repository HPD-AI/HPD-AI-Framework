using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.OpenAI;

/// <summary>
/// Sends <c>strict: false</c> for a function tool when neither the tool nor the request says otherwise.
/// </summary>
/// <remarks>
/// The Responses API does not treat an unset <c>strict</c> as false: it tries to normalize the schema into strict mode,
/// where every property is required. A parameter with a default would then have to be filled in by the model, which
/// guesses a value instead of leaving the default to the tool. Chat Completions stays non-strict when unset and does not
/// need this. Strict mode remains available through the <c>strict</c> additional property of the tool or of the
/// <see cref="ChatOptions"/>. Only tools are touched; the strictness of a JSON schema response format is not.
/// </remarks>
internal sealed class OpenAIToolStrictnessChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    private const string StrictKey = "strict"; // the key Microsoft.Extensions.AI.OpenAI reads
    private readonly ConditionalWeakTable<AITool, AITool> _nonStrict = new();

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        InnerClient.GetResponseAsync(messages, Apply(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        InnerClient.GetStreamingResponseAsync(messages, Apply(options), cancellationToken);

    private ChatOptions? Apply(ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 } tools || options.AdditionalProperties?.ContainsKey(StrictKey) == true)
            return options;

        AITool[]? changed = null;
        for (var index = 0; index < tools.Count; index++)
        {
            if (tools[index] is not AIFunctionDeclaration function || function.AdditionalProperties.ContainsKey(StrictKey))
                continue;
            changed ??= tools.ToArray();
            changed[index] = _nonStrict.GetValue(function, static tool => tool is AIFunction callable
                ? new NonStrictFunction(callable)
                : new NonStrictDeclaration((AIFunctionDeclaration)tool));
        }

        if (changed is null)
            return options;
        var copy = options.Clone();
        copy.Tools = changed;
        return copy;
    }

    private static Dictionary<string, object?> NonStrict(AITool tool) =>
        new(tool.AdditionalProperties, StringComparer.Ordinal) { [StrictKey] = false };

    private sealed class NonStrictFunction(AIFunction inner) : DelegatingAIFunction(inner)
    {
        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } = NonStrict(inner);
    }

    private sealed class NonStrictDeclaration(AIFunctionDeclaration inner) : AIFunctionDeclaration
    {
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override System.Text.Json.JsonElement JsonSchema => inner.JsonSchema;
        public override System.Text.Json.JsonElement? ReturnJsonSchema => inner.ReturnJsonSchema;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } = NonStrict(inner);
        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            base.GetService(serviceType, serviceKey) ?? inner.GetService(serviceType, serviceKey);
    }
}
