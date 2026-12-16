using System.Text.Json;
using HPD.Agent;
using Microsoft.Extensions.AI;
using Microsoft.ML.Tokenizers;

namespace HPD.Agent.Providers.OpenAI;

/// <summary>
/// Local tiktoken-based request counter for OpenAI chat models (proposal 059, Token counter).
/// </summary>
/// <remarks>
/// <para>
/// The text is tokenized exactly (o200k_base or cl100k_base, from the offline Microsoft.ML.Tokenizers.Data packages, so
/// there is never a network download). The message framing is OpenAI's documented counting recipe (cookbook
/// "How to count tokens with tiktoken"): 3 tokens of overhead per message, 1 extra for a <c>name</c>, 3 tokens priming the
/// reply, and the documented per-function and per-property constants for tool schemas. OpenAI does not publish the
/// server-side template, and the Responses API and newer models add framing the recipe does not describe, so the result is
/// an approximation of the wire count, not an equality. It is still better than HPD's 4-bytes-per-token estimate because
/// the text itself (the bulk of any request) is tokenized by the real vocabulary: the estimate is off by large factors
/// for code, JSON, non-Latin scripts and numbers, while the recipe's framing error is a few tokens per message.
/// </para>
/// <para>Models it cannot map to an encoding, and any non-text content (images, audio, files), return null.</para>
/// </remarks>
internal sealed class OpenAIRequestTokenCounter : IChatRequestTokenCounter
{
    public const string Id = "openai-tiktoken/v1";

    private const int TokensPerMessage = 3;
    private const int TokensPerName = 1;
    private const int ReplyPriming = 3;
    // Tool schema constants from the OpenAI community/cookbook function-counting recipe.
    private const int FuncInit = 7, PropInit = 3, PropKey = 3, EnumInit = -3, EnumItem = 3, FuncEnd = 12;

    private static readonly Lazy<Tokenizer> O200k = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));
    private static readonly Lazy<Tokenizer> Cl100k = new(() => TiktokenTokenizer.CreateForEncoding("cl100k_base"));

    public static OpenAIRequestTokenCounter Instance { get; } = new();

    public string CounterId => Id;

    public ValueTask<RequestTokenCount?> CountAsync(ChatRequestSnapshot request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<RequestTokenCount?>(Count(request));
    }

    /// <summary>The encoding for a model id, or null when it is not a model whose encoding is known.</summary>
    internal static Tokenizer? TokenizerFor(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return null;
        // Strip a provider prefix ("openai/gpt-4o") and compare case-insensitively.
        var id = modelId.Trim();
        var slash = id.LastIndexOf('/');
        if (slash >= 0) id = id[(slash + 1)..];
        id = id.ToLowerInvariant();

        if (id.StartsWith("gpt-4o", StringComparison.Ordinal) || id.StartsWith("chatgpt-4o", StringComparison.Ordinal)
            || id.StartsWith("gpt-4.1", StringComparison.Ordinal) || id.StartsWith("gpt-4.5", StringComparison.Ordinal)
            || id.StartsWith("gpt-5", StringComparison.Ordinal)
            || IsOSeries(id))
            return O200k.Value;
        if (id.StartsWith("gpt-4", StringComparison.Ordinal) || id.StartsWith("gpt-3.5", StringComparison.Ordinal))
            return Cl100k.Value;
        return null;
    }

    private static bool IsOSeries(string id) =>
        id.Length >= 2 && id[0] == 'o' && char.IsDigit(id[1]) && (id.Length == 2 || id[2] == '-');

    private static RequestTokenCount? Count(ChatRequestSnapshot request)
    {
        var tokenizer = TokenizerFor(request.ModelId);
        if (tokenizer is null)
            return null;

        long total = 0;
        if (!string.IsNullOrEmpty(request.Instructions))
            total += TokensPerMessage + Encode(tokenizer, "system") + Encode(tokenizer, request.Instructions);

        foreach (var message in request.Messages)
        {
            total += TokensPerMessage + Encode(tokenizer, RoleName(message.Role));
            if (!string.IsNullOrEmpty(message.AuthorName))
                total += TokensPerName + Encode(tokenizer, message.AuthorName);
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent text:
                        total += Encode(tokenizer, text.Text);
                        break;
                    case TextReasoningContent reasoning:
                        total += Encode(tokenizer, reasoning.Text);
                        break;
                    case FunctionCallContent call:
                        total += Encode(tokenizer, call.Name);
                        if (call.Arguments is { Count: > 0 } args)
                        {
                            if (RenderArguments(args) is not { } json)
                                return null;
                            total += Encode(tokenizer, json);
                        }
                        break;
                    case FunctionResultContent result:
                        if (!TryCountResult(tokenizer, result.Result, out var resultTokens))
                            return null;
                        total += resultTokens;
                        break;
                    case UsageContent:
                        break;
                    default:
                        // Images, audio, files, hosted content: the wire cost is not derivable from the text.
                        return null;
                }
            }
        }

        if (request.Tools is { Count: > 0 } tools)
        {
            foreach (var tool in tools)
            {
                if (tool is not AIFunctionDeclaration function)
                    return null;
                total += CountFunction(tokenizer, function);
            }
            total += FuncEnd;
        }

        return new RequestTokenCount(total + ReplyPriming);
    }

    /// <summary>Renders call arguments as JSON without reflection; null when a value is not a JSON primitive or element.</summary>
    private static string? RenderArguments(IDictionary<string, object?> arguments)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in arguments)
            {
                writer.WritePropertyName(key);
                switch (value)
                {
                    case null: writer.WriteNullValue(); break;
                    case JsonElement element: element.WriteTo(writer); break;
                    case string s: writer.WriteStringValue(s); break;
                    case bool b: writer.WriteBooleanValue(b); break;
                    case int i: writer.WriteNumberValue(i); break;
                    case long l: writer.WriteNumberValue(l); break;
                    case double d: writer.WriteNumberValue(d); break;
                    case decimal m: writer.WriteNumberValue(m); break;
                    default: return null;
                }
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string RoleName(ChatRole role) => role.Value;

    private static int Encode(Tokenizer tokenizer, string? text) =>
        string.IsNullOrEmpty(text) ? 0 : tokenizer.CountTokens(text);

    private static bool TryCountResult(Tokenizer tokenizer, object? result, out int tokens)
    {
        tokens = 0;
        switch (result)
        {
            case null:
                return true;
            case string s:
                tokens = Encode(tokenizer, s);
                return true;
            case JsonElement element:
                tokens = Encode(tokenizer, element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText());
                return true;
            case IEnumerable<AIContent> parts:
                foreach (var part in parts)
                {
                    if (part is not TextContent text)
                        return false;
                    tokens += Encode(tokenizer, text.Text);
                }
                return true;
            default:
                // Anything else would need reflection serialization to render; refuse rather than guess.
                return false;
        }
    }

    private static int CountFunction(Tokenizer tokenizer, AIFunctionDeclaration function)
    {
        var tokens = FuncInit + Encode(tokenizer, function.Name);
        if (!string.IsNullOrEmpty(function.Description))
            tokens += Encode(tokenizer, function.Description.TrimEnd('.'));

        var schema = function.JsonSchema;
        if (schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
            {
                tokens += PropInit + PropKey + Encode(tokenizer, property.Name);
                if (property.Value.ValueKind != JsonValueKind.Object)
                    continue;
                if (property.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
                    tokens += Encode(tokenizer, type.GetString());
                if (property.Value.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String)
                    tokens += Encode(tokenizer, description.GetString()?.TrimEnd('.'));
                if (property.Value.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
                {
                    tokens += EnumInit;
                    foreach (var value in values.EnumerateArray())
                        tokens += EnumItem + Encode(tokenizer, value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText());
                }
            }
        }
        return tokens;
    }
}

/// <summary>Exposes <see cref="OpenAIRequestTokenCounter"/> from the OpenAI chat client stack.</summary>
internal sealed class OpenAIRequestTokenCountingChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType == typeof(IChatRequestTokenCounter)
            ? OpenAIRequestTokenCounter.Instance
            : base.GetService(serviceType, serviceKey);
    }
}
