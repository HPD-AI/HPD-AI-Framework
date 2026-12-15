using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>The outcome of one reduction pass over a message list.</summary>
/// <param name="Messages">The list with reduced messages replaced by copies; unchanged messages are the same instances.</param>
/// <param name="ReducedResults">Number of tool results replaced by stubs.</param>
/// <param name="TokensSaved">Estimated tokens saved, measured with <see cref="ChatRequestTokenEstimator"/>.</param>
/// <param name="Originals">The messages that were replaced, in list order.</param>
/// <param name="Replacements">The stub copies, parallel to <paramref name="Originals"/> (same message IDs).</param>
internal sealed record ToolResultReductionOutcome(
    IReadOnlyList<ChatMessage> Messages,
    int ReducedResults,
    long TokensSaved,
    IReadOnlyList<ChatMessage> Originals,
    IReadOnlyList<ChatMessage> Replacements)
{
    public bool Changed => ReducedResults > 0;
}

/// <summary>
/// Replaces old, large tool results with bounded stubs (name, call ID, size, hash, head excerpt). Pure and
/// deterministic: the same input always yields the same stubs, and a second pass over its own output changes nothing.
/// </summary>
internal static class ToolResultReducer
{
    /// <summary>Marks a message whose results were reduced.</summary>
    internal const string ReducedKey = "hpd.toolResultReduced";

    internal const string StubPrefix = "[tool result reduced";

    private const int MaxExcerptCharacters = 800;

    public static void Validate(ToolResultReduction? options)
    {
        if (options is null)
            return;
        if (options.RecentToolCallGroups < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "RecentToolCallGroups cannot be negative.");
        if (options.MaxResultTokens < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxResultTokens must be at least 1.");
    }

    /// <summary>
    /// Reduces eligible results. A tool-call group is eligible when it is selectable, complete, outside the newest
    /// <see cref="ToolResultReduction.RecentToolCallGroups"/> tool-call groups of <paramref name="history"/>, and (when
    /// <paramref name="candidates"/> is given) wholly inside the candidate set, so a protected tail is never touched.
    /// </summary>
    public static ToolResultReductionOutcome Reduce(
        IReadOnlyList<ChatMessage> history,
        ToolResultReduction options,
        IReadOnlySet<ChatMessage>? candidates = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(options);
        Validate(options);

        var index = CompactionGroupIndex.Build(history);
        var toolGroups = index.Groups.Where(static g => g.Kind == CompactionGroupKind.ToolCall && !g.Orphan).ToList();
        var older = toolGroups.Take(Math.Max(0, toolGroups.Count - options.RecentToolCallGroups));

        var replaced = new Dictionary<ChatMessage, ChatMessage>(ReferenceEqualityComparer.Instance);
        var reduced = 0;
        long saved = 0;
        foreach (var group in older)
        {
            if (!group.Selectable)
                continue;
            if (candidates is not null && !group.Messages.All(candidates.Contains))
                continue;

            var names = group.Messages
                .SelectMany(static m => m.Contents.OfType<FunctionCallContent>())
                .Where(static c => !string.IsNullOrEmpty(c.CallId))
                .GroupBy(static c => c.CallId!, StringComparer.Ordinal)
                .ToDictionary(static g => g.Key, static g => g.First().Name, StringComparer.Ordinal);

            foreach (var message in group.Messages)
            {
                if (message.Role == ChatRole.Assistant || !message.Contents.OfType<FunctionResultContent>().Any())
                    continue;
                var copy = ReduceMessage(message, names, options.MaxResultTokens, out var count, out var messageSaved);
                if (count == 0)
                    continue;
                replaced[message] = copy;
                reduced += count;
                saved += messageSaved;
            }
        }

        if (reduced == 0)
            return new ToolResultReductionOutcome(history, 0, 0, [], []);

        var originals = history.Where(replaced.ContainsKey).ToList();
        return new ToolResultReductionOutcome(
            history.Select(m => replaced.TryGetValue(m, out var copy) ? copy : m).ToList(),
            reduced,
            saved,
            originals,
            originals.Select(m => replaced[m]).ToList());
    }

    private static ChatMessage ReduceMessage(
        ChatMessage message,
        IReadOnlyDictionary<string, string> names,
        int maxResultTokens,
        out int reducedCount,
        out long tokensSaved)
    {
        reducedCount = 0;
        tokensSaved = 0;
        var contents = new List<AIContent>(message.Contents.Count);
        foreach (var content in message.Contents)
        {
            if (content is FunctionResultContent result && TryStub(result, names, maxResultTokens, out var stub, out var delta))
            {
                contents.Add(stub);
                reducedCount++;
                tokensSaved += delta;
            }
            else
            {
                contents.Add(content);
            }
        }
        if (reducedCount == 0)
            return message;

        var properties = message.AdditionalProperties is null
            ? new AdditionalPropertiesDictionary()
            : new AdditionalPropertiesDictionary(message.AdditionalProperties);
        properties[ReducedKey] = true;
        return new ChatMessage(message.Role, contents)
        {
            MessageId = message.MessageId,
            AuthorName = message.AuthorName,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = properties
        };
    }

    private static bool TryStub(
        FunctionResultContent result,
        IReadOnlyDictionary<string, string> names,
        int maxResultTokens,
        out FunctionResultContent stub,
        out long saved)
    {
        stub = result;
        saved = 0;
        if (result.Result is string existing && existing.StartsWith(StubPrefix, StringComparison.Ordinal))
            return false;

        var before = TokensOf(result);
        if (before <= maxResultTokens)
            return false;

        var text = TextOf(result.Result);
        var name = result.CallId is not null && names.TryGetValue(result.CallId, out var n) ? n : "unknown";
        var excerptLength = Math.Min(MaxExcerptCharacters, Math.Max(0, maxResultTokens));
        var excerpt = Head(text, excerptLength);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
        var body = new StringBuilder()
            .Append(StubPrefix).Append(": tool=").Append(name)
            .Append(", callId=").Append(result.CallId)
            .Append(", size=~").Append(before).Append(" tokens (").Append(text.Length).Append(" chars)")
            .Append(", sha256=").Append(hash).Append("]");
        if (excerpt.Length > 0)
            body.Append("\nHead excerpt:\n").Append(excerpt).Append(excerpt.Length < text.Length ? "\n[... truncated]" : "");

        var candidate = new FunctionResultContent(result.CallId ?? string.Empty, body.ToString())
        {
            Exception = result.Exception
        };
        var after = TokensOf(candidate);
        if (after >= before)
            return false;

        stub = candidate;
        saved = before - after;
        return true;
    }

    private static long TokensOf(FunctionResultContent content) =>
        ChatRequestTokenEstimator.EstimateMessage(new ChatMessage(ChatRole.Tool, [content]));

    private static string Head(string text, int length)
    {
        if (length <= 0 || text.Length == 0)
            return string.Empty;
        if (text.Length <= length)
            return text;
        var cut = length;
        if (char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut];
    }

    private static string TextOf(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        System.Text.Json.JsonElement e => e.ValueKind == System.Text.Json.JsonValueKind.Undefined ? string.Empty : e.GetRawText(),
        System.Text.Json.Nodes.JsonNode node => node.ToJsonString(),
        IEnumerable<AIContent> parts => string.Join("\n", parts.Select(static p => p is TextContent t ? t.Text : $"[{p.GetType().Name}]")),
        _ => value.ToString() ?? string.Empty
    };
}
