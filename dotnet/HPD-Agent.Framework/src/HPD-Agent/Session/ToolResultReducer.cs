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
/// Replaces old, large tool results with bounded stubs. Pure and deterministic: the same input always yields the
/// same stubs, and a second pass over its own output changes nothing.
/// <para>
/// Stub format (the first line is always <c>[tool result reduced: ...]</c>):
/// </para>
/// <code>
/// [tool result reduced: tool=NAME, callId=ID, size=~N tokens (M chars), sha256=HEX16]
/// Content references (full output is retrievable with the Content tool: stat/read by contentId):
/// - contentId=ID, version=V, mediaType=T, sizeBytes=N, digest=HEX, sensitivity=S, disposition=D[, internalOnly]
///   parts: stdout (text/plain, 1234 bytes, digest=HEX); stderr (...)
/// Head excerpt:
/// HEAD OF RESULT, each reference shown as [content reference: contentId=ID]
/// [... truncated]
/// </code>
/// <para>
/// The references block appears only when the result holds ContentReference values (any depth; live
/// <see cref="ContentReference"/>, <see cref="System.Text.Json.JsonElement"/>, <see cref="System.Text.Json.Nodes.JsonNode"/>
/// or JSON text). References are carried verbatim in meaning and never dropped. A result that is itself a reference is
/// never reduced, and a stub that would not be smaller than the original is not used.
/// </para>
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

        var refs = new List<ReferenceInfo>();
        string? redacted = null;
        if (!TryFindReferences(result.Result, refs, out redacted, out var rootIsReference))
            refs.Clear();
        if (rootIsReference)
            return false;

        var text = TextOf(result.Result);
        var excerptSource = redacted ?? text;
        var name = result.CallId is not null && names.TryGetValue(result.CallId, out var n) ? n : "unknown";
        var excerptLength = Math.Min(MaxExcerptCharacters, Math.Max(0, maxResultTokens));
        var excerpt = Head(excerptSource, excerptLength);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
        var body = new StringBuilder()
            .Append(StubPrefix).Append(": tool=").Append(name)
            .Append(", callId=").Append(result.CallId)
            .Append(", size=~").Append(before).Append(" tokens (").Append(text.Length).Append(" chars)")
            .Append(", sha256=").Append(hash).Append("]");
        if (refs.Count > 0)
        {
            body.Append(refs.All(static r => r.InternalOnly)
                ? "\nContent references (internal only; the model cannot retrieve them):"
                : "\nContent references (retrieve the full output with the Content tool: stat/read by contentId; entries marked internalOnly are not retrievable):");
            foreach (var reference in refs)
                reference.AppendTo(body);
        }
        if (excerpt.Length > 0)
            body.Append("\nHead excerpt:\n").Append(excerpt).Append(excerpt.Length < excerptSource.Length ? "\n[... truncated]" : "");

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

    private const string RefMarker = "[content reference: contentId=";

    /// <summary>
    /// Finds every ContentReference in a result. <paramref name="redacted"/> is the result text with each reference
    /// replaced by a short marker (null when there are none). Returns false when the shape cannot be inspected.
    /// </summary>
    private static bool TryFindReferences(object? value, List<ReferenceInfo> refs, out string? redacted, out bool rootIsReference)
    {
        redacted = null;
        rootIsReference = false;
        try
        {
            System.Text.Json.Nodes.JsonNode? node;
            switch (value)
            {
                case null:
                    return false;
                case ContentReference live:
                    rootIsReference = true;
                    refs.Add(ReferenceInfo.From(live));
                    return true;
                case string s:
                    var trimmed = s.AsSpan().TrimStart();
                    if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '[') || !s.Contains("contentId", StringComparison.OrdinalIgnoreCase))
                        return false;
                    node = System.Text.Json.Nodes.JsonNode.Parse(s);
                    break;
                case System.Text.Json.JsonElement e:
                    if (e.ValueKind is System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null)
                        return false;
                    node = System.Text.Json.Nodes.JsonNode.Parse(e.GetRawText());
                    break;
                case System.Text.Json.Nodes.JsonNode n:
                    node = n.DeepClone();
                    break;
                default:
                    node = ToNodeWithLiveReferences(value);
                    break;
            }
            if (node is null)
                return false;
            if (node is System.Text.Json.Nodes.JsonObject root && ReferenceInfo.TryParse(root, out _))
                rootIsReference = true;
            var rewritten = Redact(node, refs);
            if (refs.Count == 0)
                return false;
            redacted = rewritten?.ToJsonString() ?? "null";
            return true;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    private static System.Text.Json.Nodes.JsonNode? ToNodeWithLiveReferences(object value)
    {
        if (value is IEnumerable<AIContent>)
            return null;
        return System.Text.Json.JsonSerializer.SerializeToNode(value, value.GetType(), ReferenceSerializerOptions);
    }

    private static readonly System.Text.Json.JsonSerializerOptions ReferenceSerializerOptions = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        MaxDepth = 64
    };

    private static System.Text.Json.Nodes.JsonNode? Redact(System.Text.Json.Nodes.JsonNode? node, List<ReferenceInfo> refs)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                if (ReferenceInfo.TryParse(obj, out var info))
                {
                    refs.Add(info);
                    return System.Text.Json.Nodes.JsonValue.Create(RefMarker + info.ContentId + "]");
                }
                foreach (var key in obj.Select(static p => p.Key).ToList())
                {
                    var child = obj[key];
                    var replaced = Redact(child, refs);
                    if (!ReferenceEquals(child, replaced))
                        obj[key] = replaced;
                }
                return obj;
            case System.Text.Json.Nodes.JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var child = array[i];
                    var replaced = Redact(child, refs);
                    if (!ReferenceEquals(child, replaced))
                        array[i] = replaced;
                }
                return array;
            default:
                return node;
        }
    }

    /// <summary>The model-readable facts of one ContentReference, read from either its live or its JSON shape.</summary>
    private sealed record ReferenceInfo(
        string ContentId, string? Version, string MediaType, long SizeBytes, string Digest,
        string? Sensitivity, string? Disposition, string? ExpiresAt, IReadOnlyList<PartInfo> Parts)
    {
        public bool InternalOnly => string.Equals(Disposition, nameof(ContentDisposition.InternalOnly), StringComparison.Ordinal);

        public static ReferenceInfo From(ContentReference r) => new(
            r.ContentId, r.Version, r.MediaType, r.SizeBytes, r.Digest, r.Sensitivity.ToString(), r.Disposition.ToString(),
            r.ExpiresAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            r.Parts.Select(static p => new PartInfo(p.Name, p.MediaType, p.SizeBytes, p.Digest)).ToList());

        /// <summary>A JSON object is a reference when it has the required ContentReference members with the right kinds.</summary>
        public static bool TryParse(System.Text.Json.Nodes.JsonObject obj, out ReferenceInfo info)
        {
            info = null!;
            var id = Str(obj, "contentId");
            var digest = Str(obj, "digest");
            var mediaType = Str(obj, "mediaType");
            if (id is null || digest is null || mediaType is null || !TryLong(Get(obj, "sizeBytes"), out var size) || Get(obj, "source") is not System.Text.Json.Nodes.JsonObject)
                return false;
            var parts = new List<PartInfo>();
            if (Get(obj, "parts") is System.Text.Json.Nodes.JsonArray array)
            {
                foreach (var item in array.OfType<System.Text.Json.Nodes.JsonObject>())
                {
                    var name = Str(item, "name");
                    if (name is null)
                        continue;
                    TryLong(Get(item, "sizeBytes"), out var partSize);
                    parts.Add(new PartInfo(name, Str(item, "mediaType") ?? "unknown", partSize, Str(item, "digest") ?? string.Empty));
                }
            }
            info = new ReferenceInfo(id, Str(obj, "version"), mediaType, size, digest,
                EnumName<ContentSensitivity>(Get(obj, "sensitivity")), EnumName<ContentDisposition>(Get(obj, "disposition")),
                Str(obj, "expiresAt"), parts);
            return true;
        }

        public void AppendTo(StringBuilder body)
        {
            body.Append("\n- contentId=").Append(ContentId);
            if (Version is not null)
                body.Append(", version=").Append(Version);
            body.Append(", mediaType=").Append(MediaType).Append(", sizeBytes=").Append(SizeBytes).Append(", digest=").Append(Digest);
            if (Sensitivity is not null)
                body.Append(", sensitivity=").Append(Sensitivity);
            if (Disposition is not null)
                body.Append(", disposition=").Append(Disposition);
            if (ExpiresAt is not null)
                body.Append(", expiresAt=").Append(ExpiresAt);
            if (InternalOnly)
                body.Append(", internalOnly");
            if (Parts.Count > 0)
                body.Append("\n  parts: ").Append(string.Join("; ", Parts.Select(static p =>
                    $"{p.Name} ({p.MediaType}, {p.SizeBytes} bytes, digest={p.Digest})")));
        }

        private static System.Text.Json.Nodes.JsonNode? Get(System.Text.Json.Nodes.JsonObject obj, string name)
        {
            foreach (var pair in obj)
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            return null;
        }

        private static string? Str(System.Text.Json.Nodes.JsonObject obj, string name) =>
            Get(obj, name) is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private static bool TryLong(System.Text.Json.Nodes.JsonNode? node, out long value)
        {
            value = 0;
            return node is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out value);
        }

        private static string? EnumName<T>(System.Text.Json.Nodes.JsonNode? node) where T : struct, Enum
        {
            if (node is not System.Text.Json.Nodes.JsonValue v)
                return null;
            if (v.TryGetValue<string>(out var s))
                return s;
            return v.TryGetValue<int>(out var i) && Enum.IsDefined(typeof(T), i) ? ((T)(object)i).ToString() : null;
        }
    }

    private sealed record PartInfo(string Name, string MediaType, long SizeBytes, string Digest);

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
