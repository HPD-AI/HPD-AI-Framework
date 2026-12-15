using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>Token estimate for a whole chat request, split by component (proposal 028 sections 5-6).</summary>
/// <param name="MessagesTokens">Estimated tokens for the message list.</param>
/// <param name="InstructionsTokens">Estimated tokens for the system instructions.</param>
/// <param name="ToolDefinitionTokens">Estimated tokens for the visible tool declarations and schemas.</param>
/// <param name="HasUnmeasuredContent">True when some content had no known shape and received the conservative allowance.</param>
internal readonly record struct ChatRequestTokenEstimate(
    long MessagesTokens,
    long InstructionsTokens,
    long ToolDefinitionTokens,
    bool HasUnmeasuredContent)
{
    public long TotalTokens => MessagesTokens + InstructionsTokens + ToolDefinitionTokens;
}

/// <summary>
/// Deterministic, allocation-light, AOT-safe content-aware fallback token estimator.
/// Sizes the normalized request in UTF-8 bytes and divides by <see cref="BytesPerToken"/>.
/// The ratio and rules are versioned by <see cref="FallbackVersion"/>; do not change them silently.
/// </summary>
internal static class ChatRequestTokenEstimator
{
    /// <summary>Identifier recorded alongside any estimate produced by this class.</summary>
    public const string FallbackVersion = "utf8-bytes-per-4/v1";

    public const int BytesPerToken = 4;

    /// <summary>Conservative allowance, in bytes, for content whose shape is unknown.</summary>
    public const int UnknownContentBytes = 64;

    /// <summary>Bytes charged for non-function tool declarations (hosted tools) beyond name and description.</summary>
    public const int HostedToolBytes = 32;

    private const int MaxDepth = 12;

    public static ChatRequestTokenEstimate EstimateRequest(
        IEnumerable<ChatMessage>? messages,
        string? instructions = null,
        IEnumerable<AITool>? tools = null)
    {
        var unknown = false;
        var messageBytes = MessageBytes(messages, ref unknown);
        var instructionBytes = Utf8(instructions);
        var toolBytes = ToolBytes(tools);
        return new ChatRequestTokenEstimate(
            ToTokens(messageBytes),
            ToTokens(instructionBytes),
            ToTokens(toolBytes),
            unknown);
    }

    /// <summary>Estimated tokens for messages alone (at least 1, matching the legacy estimators).</summary>
    public static long EstimateMessages(IEnumerable<ChatMessage>? messages)
    {
        var unknown = false;
        return Math.Max(1, ToTokens(MessageBytes(messages, ref unknown)));
    }

    /// <summary>Estimated tokens for a single message (at least 1).</summary>
    public static long EstimateMessage(ChatMessage message)
    {
        var unknown = false;
        return Math.Max(1, ToTokens(ContentBytes(message, ref unknown)));
    }

    public static long EstimateInstructions(string? instructions) => ToTokens(Utf8(instructions));

    public static long EstimateTools(IEnumerable<AITool>? tools) => ToTokens(ToolBytes(tools));

    private static long ToTokens(long bytes) =>
        bytes <= 0 ? 0 : (bytes + BytesPerToken - 1) / BytesPerToken;

    private static long MessageBytes(IEnumerable<ChatMessage>? messages, ref bool unknown)
    {
        long total = 0;
        if (messages is null)
            return 0;
        foreach (var message in messages)
            total += ContentBytes(message, ref unknown);
        return total;
    }

    private static long ContentBytes(ChatMessage message, ref bool unknown)
    {
        long total = 0;
        foreach (var content in message.Contents)
            total += ContentBytes(content, ref unknown);
        return total;
    }

    private static long ContentBytes(AIContent content, ref bool unknown)
    {
        switch (content)
        {
            case TextReasoningContent reasoning:
                return Utf8(reasoning.Text) + Utf8(reasoning.ProtectedData);
            case TextContent text:
                return Utf8(text.Text);
            case FunctionCallContent call:
                return Utf8(call.CallId) + Utf8(call.Name) + ArgumentBytes(call.Arguments);
            case FunctionResultContent result:
                return Utf8(result.CallId) + ValueBytes(result.Result, 0) +
                    (result.Exception is { } ex ? Utf8(ex.Message) : 0);
            case ErrorContent error:
                return Utf8(error.Message) + Utf8(error.ErrorCode) + ValueBytes(error.Details, 0);
            case DataContent data:
                return data.Data.Length + Utf8(data.MediaType) + Utf8(data.Name);
            case UriContent uri:
                return Utf8(uri.Uri?.OriginalString) + Utf8(uri.MediaType);
            case HostedFileContent file:
                return Utf8(file.FileId) + Utf8(file.MediaType) + Utf8(file.Name);
            case UsageContent:
                return 0;
            default:
                unknown = true;
                return UnknownContentBytes;
        }
    }

    private static long ArgumentBytes(IDictionary<string, object?>? arguments)
    {
        if (arguments is null)
            return 0;
        long total = 0;
        foreach (var (key, value) in arguments)
            total += Utf8(key) + ValueBytes(value, 0);
        return total;
    }

    private static long ToolBytes(IEnumerable<AITool>? tools)
    {
        if (tools is null)
            return 0;
        long total = 0;
        foreach (var tool in tools)
        {
            total += Utf8(tool.Name) + Utf8(tool.Description);
            if (tool is AIFunctionDeclaration declaration)
                total += declaration.JsonSchema.ValueKind == JsonValueKind.Undefined
                    ? 0
                    : Utf8(declaration.JsonSchema.GetRawText());
            else
                total += HostedToolBytes;
        }
        return total;
    }

    /// <summary>Sizes an arbitrary result/argument value by manual walking; never uses reflection.</summary>
    private static long ValueBytes(object? value, int depth)
    {
        switch (value)
        {
            case null:
                return 0;
            case string s:
                return Utf8(s);
            case JsonElement element:
                return element.ValueKind == JsonValueKind.Undefined ? 0 : Utf8(element.GetRawText());
            case JsonNode node:
                return Utf8(node.ToJsonString());
            case AIContent content:
                var unknown = false;
                return ContentBytes(content, ref unknown);
            case byte[] bytes:
                return bytes.Length;
            case Exception exception:
                return Utf8(exception.Message);
            case bool:
                return 5;
            case IFormattable formattable:
                return Utf8(formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
        }

        if (depth >= MaxDepth)
            return UnknownContentBytes;

        if (value is IDictionary dictionary)
        {
            long total = 0;
            foreach (DictionaryEntry entry in dictionary)
                total += Utf8(entry.Key?.ToString()) + ValueBytes(entry.Value, depth + 1);
            return total;
        }
        if (value is IEnumerable enumerable)
        {
            long total = 0;
            foreach (var item in enumerable)
                total += ValueBytes(item, depth + 1);
            return total;
        }
        // Unknown object shape: ToString is cheap and deterministic enough; never below the allowance.
        return Math.Max(UnknownContentBytes, Utf8(value.ToString()));
    }

    private static long Utf8(string? value) =>
        string.IsNullOrEmpty(value) ? 0 : Encoding.UTF8.GetByteCount(value);
}
