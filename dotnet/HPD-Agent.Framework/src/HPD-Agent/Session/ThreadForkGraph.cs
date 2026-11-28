using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Projects durable thread lineage into user-visible fork choice groups. Read it through
/// <see cref="Agent.GetThreadGraphAsync"/>.
/// </summary>
internal static class ThreadForkGraph
{
    /// <summary>
    /// Returns the visible main-agent threads whose history the fork groups read: every fork and
    /// every thread on its lineage.
    /// </summary>
    public static IReadOnlyList<ThreadDescriptor> SelectThreadsToProject(IReadOnlyList<ThreadDescriptor> descriptors)
    {
        var byId = descriptors.ToDictionary(descriptor => descriptor.Key.ThreadId, StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var descriptor in descriptors.Where(static descriptor => descriptor.Fork is not null && IsVisibleBranch(descriptor)))
        {
            var current = descriptor;
            while (selected.Add(current.Key.ThreadId) &&
                current.Fork is { } fork &&
                byId.TryGetValue(fork.SourceThreadId, out var source) &&
                IsVisibleBranch(source))
            {
                current = source;
            }
        }

        return descriptors.Where(descriptor => selected.Contains(descriptor.Key.ThreadId)).ToArray();
    }

    /// <summary>
    /// Builds fork groups for ordinary user-visible branches.
    /// Direct lineage remains on <see cref="Thread.ForkedFrom"/>; groups are semantic
    /// choice points based on canonical shared context.
    /// </summary>
    /// <param name="threads">The projected threads <see cref="SelectThreadsToProject"/> chose.</param>
    /// <param name="descriptors">The session's thread descriptors, by thread id.</param>
    public static IReadOnlyList<ThreadForkGroup> BuildVisibleForkGroups(
        IReadOnlyList<Thread> threads,
        IReadOnlyDictionary<string, ThreadDescriptor> descriptors)
    {
        var threadsById = threads.ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        var groups = threads
            .Where(IsVisibleBranchThread)
            .Where(thread => thread.ForkedFrom != null)
            .Select(thread => new
            {
                Thread = thread,
                Key = ResolveForkGroupKey(thread, threadsById)
            })
            .Where(entry => threadsById.TryGetValue(entry.Key.SourceThreadId, out var sourceThread) &&
                IsVisibleBranchThread(sourceThread))
            .GroupBy(
                entry => entry.Key,
                entry => entry.Thread,
                ForkGroupKeyComparer.Instance)
            .OrderBy(group => group.Key.SourceThreadId, StringComparer.Ordinal)
            .ThenBy(group => group.Min(thread => thread.ForkedAtMessageIndex ?? -1))
            .ThenBy(group => group.Key.ForkedAtMessageId ?? string.Empty, StringComparer.Ordinal);

        var forkGroups = new List<ThreadForkGroup>();
        foreach (var group in groups)
        {
            if (!threadsById.TryGetValue(group.Key.SourceThreadId, out var sourceThread))
                continue;
            if (!IsVisibleBranchThread(sourceThread))
                continue;

            var forks = group
                // A projected thread's CreatedAt is when it was projected; the descriptor's is when it was created.
                .OrderBy(thread => descriptors[thread.Id].CreatedAt)
                .ThenBy(thread => thread.Id, StringComparer.Ordinal)
                .ToList();

            var sourceChoice = ResolveMemberChoiceMessage(sourceThread, group.Key.ForkedAtMessageId);
            var members = new List<ThreadForkGroupMember>
            {
                new(
                    descriptors[sourceThread.Id],
                    Index: 0,
                    IsSource: true,
                    sourceChoice.MessageId,
                    sourceChoice.Index)
            };

            for (var i = 0; i < forks.Count; i++)
            {
                var forkChoice = ResolveMemberChoiceMessage(forks[i], group.Key.ForkedAtMessageId);
                members.Add(new ThreadForkGroupMember(
                    descriptors[forks[i].Id],
                    i + 1,
                    IsSource: false,
                    forkChoice.MessageId,
                    forkChoice.Index));
            }

            var forkedAtMessageIndex = forks
                .Select(thread => thread.ForkedAtMessageIndex)
                .FirstOrDefault(index => index != null);

            forkGroups.Add(new ThreadForkGroup(
                CreateForkGroupId(group.Key.SourceThreadId, group.Key.ForkedAtMessageId),
                group.Key.SourceThreadId,
                group.Key.ForkedAtMessageId,
                forkedAtMessageIndex,
                ResolveChoiceMessageIndex(forkedAtMessageIndex),
                members));
        }

        return forkGroups;
    }

    private static ForkGroupKey ResolveForkGroupKey(
        Thread forkThread,
        IReadOnlyDictionary<string, Thread> threadsById)
    {
        var sourceThread = ResolveForkGroupSourceThread(forkThread, threadsById);
        return new ForkGroupKey(sourceThread.Id, forkThread.ForkedAtMessageId);
    }

    private static Thread ResolveForkGroupSourceThread(
        Thread forkThread,
        IReadOnlyDictionary<string, Thread> threadsById)
    {
        if (!threadsById.TryGetValue(forkThread.ForkedFrom ?? string.Empty, out var directSource))
            return forkThread;

        if (forkThread.ForkedAtMessageId is not { Length: > 0 } forkedAtMessageId)
            return ResolveRootThread(forkThread, threadsById) ?? directSource;

        foreach (var ancestor in EnumerateForkGroupSourceCandidates(forkThread, directSource, threadsById))
        {
            if (ancestor.Messages.Any(message => string.Equals(message.MessageId, forkedAtMessageId, StringComparison.Ordinal)))
                return ancestor;
        }

        return directSource;
    }

    private static Thread? ResolveRootThread(
        Thread thread,
        IReadOnlyDictionary<string, Thread> threadsById)
    {
        foreach (var ancestor in EnumerateOrderedAncestors(thread, threadsById))
        {
            if (IsVisibleBranchThread(ancestor))
                return ancestor;
        }

        var current = thread;
        while (current.ForkedFrom is { Length: > 0 } parentId &&
            threadsById.TryGetValue(parentId, out var parent))
        {
            current = parent;
        }

        return IsVisibleBranchThread(current) ? current : null;
    }

    private static IEnumerable<Thread> EnumerateForkGroupSourceCandidates(
        Thread forkThread,
        Thread directSource,
        IReadOnlyDictionary<string, Thread> threadsById)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ancestor in EnumerateOrderedAncestors(forkThread, threadsById))
        {
            if (seen.Add(ancestor.Id) && IsVisibleBranchThread(ancestor))
                yield return ancestor;
        }

        if (seen.Add(directSource.Id) && IsVisibleBranchThread(directSource))
            yield return directSource;
    }

    private static IEnumerable<Thread> EnumerateOrderedAncestors(
        Thread thread,
        IReadOnlyDictionary<string, Thread> threadsById)
    {
        if (thread.Ancestors is null)
            yield break;

        foreach (var ancestorId in thread.Ancestors
            .OrderBy(pair => ParseAncestorDepth(pair.Key))
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value))
        {
            if (threadsById.TryGetValue(ancestorId, out var ancestor))
                yield return ancestor;
        }
    }

    private static bool IsVisibleBranchThread(Thread thread) =>
        thread.Kind == ThreadKind.MainAgent &&
        thread.Visibility == ThreadVisibility.Visible;

    private static bool IsVisibleBranch(ThreadDescriptor thread) =>
        thread.Kind == ThreadKind.MainAgent &&
        thread.Visibility == ThreadVisibility.Visible;

    private static string CreateForkGroupId(string sourceThreadId, string? forkedAtMessageId) =>
        $"{sourceThreadId}@{forkedAtMessageId ?? "root"}";

    private static int ResolveChoiceMessageIndex(int? forkedAtMessageIndex) =>
        forkedAtMessageIndex is null ? 0 : forkedAtMessageIndex.Value + 1;

    private static (string? MessageId, int? Index) ResolveMemberChoiceMessage(
        Thread thread,
        string? forkedAtMessageId)
    {
        if (thread.Messages.Count == 0)
            return (null, null);

        if (forkedAtMessageId is null)
            return ResolveFirstUserMessageAtOrAfter(thread, 0) ??
                (thread.Messages[0].MessageId, 0);

        if (!TryFindMessageIndex(thread, forkedAtMessageId, out var boundaryIndex))
            return (null, null);

        return ResolveFirstUserMessageAtOrAfter(thread, boundaryIndex) ??
            ResolveMessageAt(thread, boundaryIndex + 1);
    }

    private static (string? MessageId, int? Index)? ResolveFirstUserMessageAtOrAfter(Thread thread, int startIndex)
    {
        for (var index = Math.Max(0, startIndex); index < thread.Messages.Count; index++)
        {
            if (thread.Messages[index].Role == ChatRole.User)
                return (thread.Messages[index].MessageId, index);
        }

        return null;
    }

    private static (string? MessageId, int? Index) ResolveMessageAt(Thread thread, int index)
    {
        if (index < 0 || index >= thread.Messages.Count)
            return (null, null);

        return (thread.Messages[index].MessageId, index);
    }

    private static bool TryFindMessageIndex(Thread thread, string messageId, out int index)
    {
        for (index = 0; index < thread.Messages.Count; index++)
        {
            if (string.Equals(thread.Messages[index].MessageId, messageId, StringComparison.Ordinal))
                return true;
        }

        index = -1;
        return false;
    }

    private static int ParseAncestorDepth(string value) =>
        int.TryParse(value, out var depth) ? depth : int.MaxValue;

    private readonly record struct ForkGroupKey(string SourceThreadId, string? ForkedAtMessageId);

    private sealed class ForkGroupKeyComparer : IEqualityComparer<ForkGroupKey>
    {
        public static readonly ForkGroupKeyComparer Instance = new();

        public bool Equals(ForkGroupKey x, ForkGroupKey y) =>
            StringComparer.Ordinal.Equals(x.SourceThreadId, y.SourceThreadId) &&
            StringComparer.Ordinal.Equals(x.ForkedAtMessageId, y.ForkedAtMessageId);

        public int GetHashCode(ForkGroupKey obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.SourceThreadId),
                obj.ForkedAtMessageId is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.ForkedAtMessageId));
    }
}

/// <summary>A session's threads and the branch choices among them.</summary>
/// <param name="Threads">Every thread of the session.</param>
/// <param name="ForkGroups">The branch choices, one per source thread and fork point.</param>
public sealed record ThreadGraph(
    IReadOnlyList<ThreadDescriptor> Threads,
    IReadOnlyList<ThreadForkGroup> ForkGroups);

/// <summary>A set of branches that diverge from the same point of the same conversation.</summary>
/// <param name="Id">Stable graph-local id: the source thread and fork message.</param>
/// <param name="SourceThreadId">The visible thread that owns the shared history.</param>
/// <param name="ForkedAtMessageId">The last shared message, or null when the forks share no history.</param>
/// <param name="ForkedAtMessageIndex">The index of the last shared message.</param>
/// <param name="ChoiceMessageIndex">The transcript index where the branches differ.</param>
/// <param name="Members">The source thread, then its forks oldest first.</param>
public sealed record ThreadForkGroup(
    string Id,
    string SourceThreadId,
    string? ForkedAtMessageId,
    int? ForkedAtMessageIndex,
    int ChoiceMessageIndex,
    IReadOnlyList<ThreadForkGroupMember> Members);

/// <summary>One branch of a <see cref="ThreadForkGroup"/>.</summary>
/// <param name="Thread">The branch's thread.</param>
/// <param name="Index">The branch's position in the group; the source is 0.</param>
/// <param name="IsSource">Whether this branch is the group's source thread.</param>
/// <param name="ChoiceMessageId">The message in this branch where the branch control belongs.</param>
/// <param name="ChoiceMessageIndex">That message's index in this branch.</param>
public sealed record ThreadForkGroupMember(
    ThreadDescriptor Thread,
    int Index,
    bool IsSource,
    string? ChoiceMessageId,
    int? ChoiceMessageIndex);
