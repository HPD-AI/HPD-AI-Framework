using Microsoft.Extensions.AI;

namespace HPD.Agent;

internal enum CompactionGroupKind
{
    User,
    AssistantText,
    ToolCall,
    Summary
}

/// <summary>An atomic run of messages that compaction selects or protects as one unit.</summary>
internal sealed class CompactionGroup
{
    internal CompactionGroup(CompactionGroupKind kind) => Kind = kind;

    public CompactionGroupKind Kind { get; }

    /// <summary>The group's messages in list order. A tool-call group's messages need not be adjacent.</summary>
    public List<ChatMessage> Messages { get; } = [];

    /// <summary>Position of the group's first message in the indexed list.</summary>
    public int FirstMessageIndex { get; internal set; } = int.MaxValue;

    public long EstimatedTokens { get; internal set; }

    /// <summary>False when a tool call has no matching result in the list (the call is still in flight).</summary>
    public bool Selectable { get; internal set; } = true;

    /// <summary>A tool-result message whose call is not in the list; it is selectable but belongs to no call.</summary>
    public bool Orphan { get; internal set; }

    /// <summary>A user message copied forward by user-message preservation; it never starts a turn.</summary>
    public bool Carried { get; internal set; }

    /// <summary>Index into <see cref="CompactionGroupIndex.Turns"/>.</summary>
    public int TurnIndex { get; internal set; }

    internal List<int> Indexes { get; } = [];
    internal HashSet<string> CallIds { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> ResultIds { get; } = new(StringComparer.Ordinal);
}

/// <summary>A run of groups from one user group to the next. The first turn may have no user (a leading summary).</summary>
internal sealed class CompactionTurn
{
    public required string Key { get; init; }
    public bool HasUser { get; init; }
    public List<CompactionGroup> Groups { get; } = [];
}

/// <summary>
/// The only selection input for compaction: a message list grouped into atomic units (038 'Groups'). System
/// messages are not grouped. Tool results attach to their call by CallId, not adjacency.
/// </summary>
internal sealed class CompactionGroupIndex
{
    private CompactionGroupIndex(List<CompactionGroup> groups, List<CompactionTurn> turns)
    {
        Groups = groups;
        Turns = turns;
    }

    public IReadOnlyList<CompactionGroup> Groups { get; }
    public IReadOnlyList<CompactionTurn> Turns { get; }

    public static CompactionGroupIndex Build(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var groups = new List<CompactionGroup>();
        var byCallId = new Dictionary<string, CompactionGroup>(StringComparer.Ordinal);
        var pendingReasoning = new List<(ChatMessage Message, int Index)>();
        CompactionGroup? lastCallGroup = null;

        void Add(CompactionGroup group, ChatMessage message, int index)
        {
            group.Messages.Add(message);
            group.Indexes.Add(index);
            group.FirstMessageIndex = Math.Min(group.FirstMessageIndex, index);
            group.EstimatedTokens += ChatRequestTokenEstimator.EstimateMessage(message);
        }

        void FlushReasoning()
        {
            foreach (var (message, index) in pendingReasoning)
            {
                var standalone = new CompactionGroup(CompactionGroupKind.AssistantText);
                Add(standalone, message, index);
                groups.Add(standalone);
            }
            pendingReasoning.Clear();
        }

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role == ChatRole.System)
                continue;

            if (IsSummary(message))
            {
                FlushReasoning();
                var summary = new CompactionGroup(CompactionGroupKind.Summary);
                Add(summary, message, i);
                groups.Add(summary);
                continue;
            }

            if (message.Role == ChatRole.Assistant && IsReasoningOnly(message))
            {
                pendingReasoning.Add((message, i));
                continue;
            }

            var calls = message.Contents.OfType<ToolCallContent>().ToList();
            if (message.Role == ChatRole.Assistant && calls.Count > 0)
            {
                var group = new CompactionGroup(CompactionGroupKind.ToolCall);
                foreach (var (reasoning, index) in pendingReasoning)
                    Add(group, reasoning, index);
                pendingReasoning.Clear();
                Add(group, message, i);
                foreach (var call in calls)
                {
                    if (string.IsNullOrEmpty(call.CallId))
                        continue;
                    group.CallIds.Add(call.CallId);
                    byCallId[call.CallId] = group;
                }
                groups.Add(group);
                lastCallGroup = group;
                continue;
            }

            var results = message.Contents.OfType<ToolResultContent>().ToList();
            if (results.Count > 0)
            {
                var targets = results
                    .Select(result => !string.IsNullOrEmpty(result.CallId) && byCallId.TryGetValue(result.CallId, out var g) ? g : null)
                    .Where(static g => g is not null)
                    .Distinct()
                    .ToList();
                if (targets.Count == 0)
                {
                    FlushReasoning();
                    var orphan = new CompactionGroup(CompactionGroupKind.ToolCall) { Orphan = true };
                    Add(orphan, message, i);
                    groups.Add(orphan);
                    continue;
                }

                // A result message that answers calls of several groups binds them into one atomic group.
                var owner = targets[0]!;
                foreach (var other in targets.Skip(1))
                    Merge(owner, other!, groups, byCallId);
                // Reasoning between a call and its result belongs to the call.
                foreach (var (reasoning, index) in pendingReasoning)
                    Add(owner, reasoning, index);
                pendingReasoning.Clear();
                Add(owner, message, i);
                foreach (var result in results)
                    if (!string.IsNullOrEmpty(result.CallId))
                        owner.ResultIds.Add(result.CallId);
                continue;
            }

            FlushReasoning();
            var kind = message.Role == ChatRole.User ? CompactionGroupKind.User : CompactionGroupKind.AssistantText;
            var plain = new CompactionGroup(kind)
            {
                Carried = message.Role == ChatRole.User && IsCarried(message)
            };
            Add(plain, message, i);
            groups.Add(plain);
        }
        FlushReasoning();

        foreach (var group in groups)
        {
            if (group.CallIds.Count > 0 && !group.CallIds.IsSubsetOf(group.ResultIds))
                group.Selectable = false;
        }
        groups.Sort(static (a, b) => a.FirstMessageIndex.CompareTo(b.FirstMessageIndex));
        foreach (var group in groups)
        {
            var keys = group.Indexes.ToArray();
            var items = group.Messages.ToArray();
            Array.Sort(keys, items);
            group.Messages.Clear();
            group.Messages.AddRange(items);
        }

        return new CompactionGroupIndex(groups, BuildTurns(groups));
    }

    private static void Merge(
        CompactionGroup owner,
        CompactionGroup other,
        List<CompactionGroup> groups,
        Dictionary<string, CompactionGroup> byCallId)
    {
        owner.Messages.AddRange(other.Messages);
        owner.Indexes.AddRange(other.Indexes);
        owner.FirstMessageIndex = Math.Min(owner.FirstMessageIndex, other.FirstMessageIndex);
        owner.EstimatedTokens += other.EstimatedTokens;
        owner.CallIds.UnionWith(other.CallIds);
        owner.ResultIds.UnionWith(other.ResultIds);
        foreach (var id in other.CallIds)
            byCallId[id] = owner;
        groups.Remove(other);
    }

    private static List<CompactionTurn> BuildTurns(List<CompactionGroup> groups)
    {
        var turns = new List<CompactionTurn>();
        CompactionTurn? current = null;
        var ordinal = 0;
        foreach (var group in groups)
        {
            if (group.Kind == CompactionGroupKind.User && !group.Carried)
            {
                var turnId = GetTurnId(group.Messages[0]);
                current = new CompactionTurn { Key = turnId ?? $"turn-index:{ordinal}", HasUser = true };
                ordinal++;
                turns.Add(current);
            }
            else if (current is null)
            {
                current = new CompactionTurn { Key = "turn-index:leading", HasUser = false };
                turns.Add(current);
            }
            group.TurnIndex = turns.Count - 1;
            current.Groups.Add(group);
        }
        return turns;
    }

    private static bool IsSummary(ChatMessage message) =>
        message.AdditionalProperties?.ContainsKey(CompactionEvidence.PriorSummaryKey) == true;

    private static bool IsCarried(ChatMessage message) =>
        message.AdditionalProperties?.ContainsKey(ThreadCompactionEngine.CarriedUserMessageKey) == true;

    private static bool IsReasoningOnly(ChatMessage message) =>
        message.Contents.Count > 0 && message.Contents.All(static content => content is TextReasoningContent);

    private static string? GetTurnId(ChatMessage message) =>
        message.AdditionalProperties?.TryGetValue<string>(MessageTurnIdProperty.Key, out var id) == true
        && !string.IsNullOrWhiteSpace(id)
            ? id
            : null;
}
