 using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Events;

namespace HPD.Agent.TUI.Runtime;

public sealed class InMemoryAgentTuiRuntime : IHpdAgentTuiRuntime, IAgentTuiSessionThreadRuntime, IAgentTuiAgentRuntime, IAsyncDisposable
{
    private readonly Agent _agent;
    private readonly AgentTuiRuntimeScope _defaultScope;
    private readonly object _gate = new();
    private AgentTuiThreadExecution? _activeExecution;
    private string? _reservedExecutionId;

    public InMemoryAgentTuiRuntime(
        Agent agent,
        AgentTuiRuntimeScope? defaultScope = null)
    {
        _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        _defaultScope = defaultScope ?? new AgentTuiRuntimeScope(
            _agent.AgentId,
            "local-session",
            "main");
    }

    public bool CanSwitchAgents => false;

    public async Task<AgentTuiTargetResolution> ResolveInitialTargetAsync(
        AgentTuiExecutionTarget? requested,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = requested ?? new DirectAgentTuiExecutionTarget(_defaultScope);
        var scope = target.Scope;
        var store = _agent.Runtime.SessionStore;
        if (target is ControlledSubAgentTuiExecutionTarget &&
            (store is null ||
             await store.LoadSessionAsync(scope.SessionId, cancellationToken).ConfigureAwait(false) is null ||
             await store.GetThreadAsync(new ThreadKey(scope.SessionId, scope.ThreadId), cancellationToken).ConfigureAwait(false) is null))
            throw new InvalidOperationException("The controlled subagent target is not durable.");
        if (store is not null &&
            await store.LoadSessionAsync(scope.SessionId, cancellationToken).ConfigureAwait(false) is not null &&
            await store.GetThreadAsync(new ThreadKey(scope.SessionId, scope.ThreadId), cancellationToken).ConfigureAwait(false) is not null)
        {
            return new AgentTuiTargetResolution(target, IsDurable: true);
        }

        return new AgentTuiTargetResolution(target, IsDurable: store is null);
    }

    public async Task<AgentTuiExecutionTarget> EnsureDurableTargetAsync(
        AgentTuiExecutionTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        var scope = target.Scope;
        var store = _agent.Runtime.SessionStore;
        if (store is not null &&
            await store.LoadSessionAsync(scope.SessionId, cancellationToken).ConfigureAwait(false) is null)
        {
            await _agent.CreateSessionAsync(scope.SessionId, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        if (store is not null &&
            await store.GetThreadAsync(new ThreadKey(scope.SessionId, scope.ThreadId), cancellationToken).ConfigureAwait(false) is null)
        {
            await _agent.CreateThreadAsync(
                    scope.SessionId,
                    scope.ThreadId,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        return target;
    }

    public async Task<IReadOnlyList<AgentTuiAgentInfo>> ListAgentsAsync(
        CancellationToken cancellationToken = default)
    {
        var store = _agent.Runtime.AgentStore;
        if (store is null)
        {
            return [];
        }

        var ids = await store.ListIdsAsync(cancellationToken).ConfigureAwait(false);
        var agents = new List<AgentTuiAgentInfo>(ids.Count);
        foreach (var id in ids)
        {
            var stored = await store.LoadAsync(id, cancellationToken).ConfigureAwait(false);
            if (stored is not null)
            {
                agents.Add(ToAgentInfo(stored));
            }
        }

        return agents
            .OrderBy(static agent => agent.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static agent => agent.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<AgentTuiAgentInfo?> GetAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var stored = _agent.Runtime.AgentStore is { } store
            ? await store.LoadAsync(agentId, cancellationToken).ConfigureAwait(false)
            : null;
        return stored is null ? null : ToAgentInfo(stored);
    }

    public async Task<AgentTuiAgentInfo> CreateAgentAsync(
        AgentTuiCreateAgentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var store = _agent.Runtime.AgentStore
            ?? throw new InvalidOperationException("No agent store configured.");
        var id = request.AgentId;
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (await store.LoadAsync(id, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException($"Agent '{id}' already exists.");
        }

        var now = DateTime.UtcNow;
        var stored = new StoredAgent
        {
            Id = id,
            Config = request.Config,
            CreatedAt = now,
            UpdatedAt = now,
            Metadata = ToObjectDictionary(request.Metadata)
        };
        await store.SaveAsync(stored, cancellationToken).ConfigureAwait(false);
        return ToAgentInfo(stored);
    }

    public async Task<AgentTuiAgentInfo> UpdateAgentAsync(
        string agentId,
        AgentTuiUpdateAgentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var store = _agent.Runtime.AgentStore
            ?? throw new InvalidOperationException("No agent store configured.");
        var stored = await store.LoadAsync(agentId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Agent '{agentId}' was not found.");
        stored.Config = request.Config;
        stored.UpdatedAt = DateTime.UtcNow;
        await store.SaveAsync(stored, cancellationToken).ConfigureAwait(false);
        return ToAgentInfo(stored);
    }

    public async Task DeleteAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var store = _agent.Runtime.AgentStore
            ?? throw new InvalidOperationException("No agent store configured.");
        await store.DeleteAsync(agentId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentTuiSessionInfo>> ListSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        var store = _agent.Runtime.SessionStore;
        if (store is null)
        {
            return [];
        }

        var ids = await store.ListSessionIdsAsync(cancellationToken).ConfigureAwait(false);
        var sessions = new List<AgentTuiSessionInfo>(ids.Count);
        foreach (var id in ids)
        {
            var session = await store.LoadSessionAsync(id, cancellationToken).ConfigureAwait(false);
            if (session is null)
            {
                continue;
            }

            sessions.Add(ToSessionInfo(session));
        }

        return sessions
            .OrderByDescending(static session => session.LastActivity)
            .ToArray();
    }

    public async Task<IReadOnlyList<AgentTuiSessionInfo>> SearchSessionsAsync(
        AgentTuiSessionSearch? search = null,
        CancellationToken cancellationToken = default)
    {
        search ??= new AgentTuiSessionSearch();
        var sessions = await ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        var filtered = search.Metadata is { Count: > 0 }
            ? sessions.Where(session => MatchesMetadata(session.Metadata, search.Metadata))
            : sessions;

        return filtered
            .Skip(Math.Max(0, search.Offset))
            .Take(Math.Max(0, search.Limit))
            .ToArray();
    }

    public async Task<AgentTuiSessionInfo?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var session = _agent.Runtime.SessionStore is { } store
            ? await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            : null;
        return session is null ? null : ToSessionInfo(session);
    }

    public async Task<AgentTuiSessionInfo> CreateSessionAsync(
        string? sessionId = null,
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        var metadata = string.IsNullOrWhiteSpace(title)
            ? null
            : new Dictionary<string, object> { ["title"] = title };
        var id = await _agent.CreateSessionAsync(sessionId, metadata, cancellationToken)
            .ConfigureAwait(false);
        return await GetSessionAsync(id, cancellationToken).ConfigureAwait(false)
            ?? new AgentTuiSessionInfo(id, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, title);
    }

    public async Task RenameSessionAsync(
        string sessionId,
        string title,
        CancellationToken cancellationToken = default)
    {
        await UpdateSessionAsync(
                sessionId,
                new AgentTuiSessionUpdate(new Dictionary<string, object?> { ["title"] = title }),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AgentTuiSessionInfo> UpdateSessionAsync(
        string sessionId,
        AgentTuiSessionUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        var store = _agent.Runtime.SessionStore
            ?? throw new InvalidOperationException("No session store configured.");
        var session = await store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Session '{sessionId}' was not found.");
        ApplyMetadata(session.Metadata, update.Metadata);
        session.LastActivity = DateTime.UtcNow;
        await store.SaveSessionAsync(session, cancellationToken).ConfigureAwait(false);
        return ToSessionInfo(session);
    }

    public async Task DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        await _agent.DeleteSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentTuiThreadInfo>> ListThreadsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var store = _agent.Runtime.SessionStore;
        if (store is null)
        {
            return [];
        }

        var descriptors = await store.CollectThreadDescriptorsAsync(
            sessionId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var threads = new List<AgentTuiThreadInfo>(descriptors.Count);
        foreach (var descriptor in descriptors)
        {
            var thread = await store.ProjectThreadAsync(
                sessionId,
                descriptor.Key.ThreadId,
                ThreadProjectionPurpose.ThreadHistory,
                cancellationToken).ConfigureAwait(false);
            if (thread is not null)
            {
                threads.Add(ToThreadInfo(thread, sessionId));
            }
        }

        return threads
            .OrderByDescending(static thread => thread.LastActivity)
            .ThenBy(static thread => thread.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<AgentTuiThreadInfo?> GetThreadAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var thread = _agent.Runtime.SessionStore is { } store
            ? await store.ProjectThreadAsync(sessionId, threadId, ThreadProjectionPurpose.ThreadHistory, cancellationToken).ConfigureAwait(false)
            : null;
        return thread is null ? null : ToThreadInfo(thread, sessionId);
    }

    public async Task<AgentTuiThreadInfo> CreateThreadAsync(
        string agentId,
        string sessionId,
        string? threadId = null,
        string? name = null,
        CancellationToken cancellationToken = default)
        => await CreateThreadAsync(
                agentId,
                sessionId,
                new AgentTuiCreateThreadRequest(threadId, name),
                cancellationToken)
            .ConfigureAwait(false);

    public async Task<AgentTuiThreadInfo> CreateThreadAsync(
        string agentId,
        string sessionId,
        AgentTuiCreateThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var id = await _agent.CreateThreadAsync(sessionId, request.ThreadId, request.Name, cancellationToken)
            .ConfigureAwait(false);
        var store = _agent.Runtime.SessionStore
            ?? throw new InvalidOperationException("No session store configured.");
        var thread = await store.ProjectThreadAsync(sessionId, id, ThreadProjectionPurpose.ThreadHistory, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Thread '{id}' was not found after creation.");

        ApplyThreadUpdate(thread, new AgentTuiThreadUpdate(
            request.Name,
            request.Description,
            request.Tags,
            request.Metadata));
        await store.AppendThreadUpdatedAsync(thread, cancellationToken).ConfigureAwait(false);
        return ToThreadInfo(thread, sessionId);
    }

    public async Task<AgentTuiThreadForkInfo> ForkThreadAsync(
        string agentId,
        string sessionId,
        string sourceThreadId,
        AgentTuiForkThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var id = string.IsNullOrWhiteSpace(request.NewThreadId)
            ? Guid.NewGuid().ToString("N")[..12]
            : request.NewThreadId;
        var result = await _agent.ForkThreadAsync(
                sessionId,
                sourceThreadId,
                id,
                request.FromMessageId,
                new ThreadForkOptions
                {
                    Metadata = ToObjectDictionary(request.Metadata),
                    SubAgents = request.SubAgents,
                    OperationId = request.OperationId
                },
                cancellationToken)
            .ConfigureAwait(false);
        var store = _agent.Runtime.SessionStore
            ?? throw new InvalidOperationException("No session store configured.");
        var thread = await store.ProjectThreadAsync(sessionId, result.Target.ThreadId, ThreadProjectionPurpose.ThreadHistory, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Thread '{result.Target.ThreadId}' was not found after fork.");

        ApplyThreadUpdate(thread, new AgentTuiThreadUpdate(
            request.Name,
            request.Description,
            request.Tags,
            request.Metadata));
        await store.AppendThreadUpdatedAsync(thread, cancellationToken).ConfigureAwait(false);
        return new AgentTuiThreadForkInfo(
            result.OperationId,
            ToThreadInfo(thread, sessionId),
            result.SourceBoundary.SequenceNumber,
            result.SubAgentPolicy,
            result.Status,
            result.Children);
    }

    public async Task<AgentTuiThreadInfo> UpdateThreadAsync(
        string sessionId,
        string threadId,
        AgentTuiThreadUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        var store = _agent.Runtime.SessionStore
            ?? throw new InvalidOperationException("No session store configured.");
        var thread = await store.ProjectThreadAsync(sessionId, threadId, ThreadProjectionPurpose.ThreadHistory, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Thread '{threadId}' was not found.");
        ApplyThreadUpdate(thread, update);
        await store.AppendThreadUpdatedAsync(thread, cancellationToken).ConfigureAwait(false);
        return ToThreadInfo(thread, sessionId);
    }

    public async Task<AgentTuiThreadGraph> GetThreadGraphAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var store = _agent.Runtime.SessionStore;
        if (store is null)
        {
            return new AgentTuiThreadGraph([], [], []);
        }

        var descriptors = await store.CollectThreadDescriptorsAsync(
            sessionId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var threads = new List<Thread>(descriptors.Count);
        foreach (var descriptor in descriptors)
        {
            var thread = await store.ProjectThreadAsync(
                sessionId,
                descriptor.Key.ThreadId,
                ThreadProjectionPurpose.ThreadHistory,
                cancellationToken).ConfigureAwait(false);
            if (thread is not null)
            {
                threads.Add(thread);
            }
        }

        var graph = await _agent.GetThreadGraphAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var threadsById = threads.ToDictionary(static thread => thread.Id, StringComparer.Ordinal);
        return new AgentTuiThreadGraph(
            threads
                .Select(thread => ToThreadInfo(thread, sessionId))
                .OrderByDescending(static thread => thread.LastActivity)
                .ThenBy(static thread => thread.Id, StringComparer.Ordinal)
                .ToArray(),
            (graph?.ForkGroups ?? []).Select(group => ToForkGroup(group, threadsById)).ToArray(),
            BuildRuntimeChildren(threads));
    }

    public async Task<IReadOnlyList<AgentTuiSubAgentInfo>> ListSubAgentsAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var store = _agent.Runtime.SessionStore
            ?? throw new InvalidOperationException("No session store configured.");
        var registry = await new SubAgentChildRegistry(store)
            .ProjectAsync(new ThreadKey(sessionId, threadId), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var results = new List<AgentTuiSubAgentInfo>();
        foreach (var entry in registry.Entries.Values.OrderBy(static value => value.LocalId.Value, StringComparer.Ordinal))
        {
            var child = (entry as SubAgentAvailableChild)?.Child;
            // The listed model is the child's current definition, falling back to the runtime's client.
            var chat = child is null
                ? null
                : (await _agent.Definitions.GetAsync(child.ChildAgentId, cancellationToken).ConfigureAwait(false))
                    ?.Config.Clients.Chat ?? _agent.Config?.Clients.Chat;
            var descriptor = child?.ChildThread is { } route
                ? await store.GetThreadAsync(route, cancellationToken).ConfigureAwait(false)
                : null;
            results.Add(new AgentTuiSubAgentInfo(
                entry.LocalId.Value, entry.RoleName, entry.Availability, child?.ChildAgentId,
                child?.ChildThread.SessionId, child?.ChildThread.ThreadId,
                child is null ? null : (await SubAgentActivityReader.ReadAsync(store, child.ChildThread, cancellationToken).ConfigureAwait(false)).Status, descriptor?.MessageCount ?? 0,
                (entry as SubAgentChildTombstone)?.Reason,
                chat?.Provider?.Key,
                chat?.ModelName));
        }
        return results;
    }

    public async Task DeleteThreadAsync(
        string sessionId,
        string threadId,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        if (recursive)
        {
            throw new NotSupportedException("Recursive thread deletion is not supported by the in-memory TUI runtime.");
        }

        await _agent.DeleteThreadAsync(sessionId, threadId, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static AgentTuiSessionInfo ToSessionInfo(Session session)
        => new(
            session.Id,
            session.CreatedAt,
            session.LastActivity,
            GetMetadataString(session.Metadata, "title"),
            session.Metadata.ToDictionary(
                static pair => pair.Key,
                static pair => (object?)pair.Value,
                StringComparer.Ordinal));

    private static AgentTuiAgentInfo ToAgentInfo(StoredAgent agent)
        => new(
            agent.Id,
            agent.Config.Name,
            agent.CreatedAt,
            agent.UpdatedAt,
            agent.Metadata?.ToDictionary(
                static pair => pair.Key,
                static pair => (object?)pair.Value,
                StringComparer.Ordinal),
            agent.Config);

    private static AgentTuiThreadInfo ToThreadInfo(Thread thread, string sessionId)
        => new(
            thread.Id,
            sessionId,
            thread.GetDisplayName(),
            thread.Description,
            thread.CreatedAt,
            thread.LastActivity,
            thread.MessageCount,
            thread.ForkedFrom,
            thread.ForkedAtMessageId,
            thread.ForkedAtMessageIndex,
            thread.TotalForks,
            thread.Tags?.ToArray(),
            thread.Ancestors?.ToDictionary(
                static pair => pair.Key,
                static pair => pair.Value,
                StringComparer.Ordinal),
            thread.Kind,
            thread.Visibility,
            thread.ParentSessionId,
            thread.ParentThreadId,
            thread.SubAgentName,
            thread.InvocationId,
            thread.SubAgentSourceKind,
            thread.ParentToolCallId,
            thread.ContextPolicy,
            thread.Metadata.ToDictionary(
                static pair => pair.Key,
                static pair => (object?)pair.Value,
                StringComparer.Ordinal));

    private static IReadOnlyList<AgentTuiThreadRuntimeChild> BuildRuntimeChildren(IReadOnlyList<Thread> threads)
    {
        return threads
            .Where(IsRuntimeChildThread)
            .OrderBy(static thread => thread.ParentThreadId, StringComparer.Ordinal)
            .ThenBy(static thread => thread.CreatedAt)
            .ThenBy(static thread => thread.Id, StringComparer.Ordinal)
            .Select(ToRuntimeChild)
            .ToArray();
    }

    private static bool IsRuntimeChildThread(Thread thread) =>
        !string.IsNullOrWhiteSpace(thread.ParentThreadId) ||
        thread.Kind != ThreadKind.MainAgent ||
        thread.Visibility == ThreadVisibility.Hidden;

    private static AgentTuiThreadRuntimeChild ToRuntimeChild(Thread thread)
        => new(
            thread.Id,
            thread.SessionId,
            thread.ParentSessionId ?? thread.SessionId,
            thread.ParentThreadId ?? thread.ForkedFrom ?? string.Empty,
            thread.GetDisplayName(),
            thread.Kind,
            thread.Visibility,
            thread.SubAgentName,
            thread.InvocationId,
            thread.SubAgentSourceKind,
            thread.ParentToolCallId,
            thread.ContextPolicy,
            thread.SubAgentStatus,
            thread.MessageCount,
            thread.CreatedAt,
            thread.LastActivity);

    private static AgentTuiThreadForkGroup ToForkGroup(
        ThreadForkGroup group,
        IReadOnlyDictionary<string, Thread> threads)
        => new(
            group.Id,
            group.SourceThreadId,
            group.ForkedAtMessageId,
            group.ForkedAtMessageIndex,
            group.ChoiceMessageIndex,
            group.Members.Select(member => ToForkGroupMember(member, threads)).ToArray());

    private static AgentTuiThreadForkGroupMember ToForkGroupMember(
        ThreadForkGroupMember member,
        IReadOnlyDictionary<string, Thread> threads)
    {
        var id = member.Thread.Key.ThreadId;
        var thread = threads.GetValueOrDefault(id);
        return new(
            id,
            thread?.GetDisplayName() ?? member.Thread.Name ?? id,
            member.Index,
            member.IsSource,
            member.ChoiceMessageId,
            member.ChoiceMessageIndex,
            member.Thread.MessageCount,
            member.Thread.CreatedAt,
            thread?.LastActivity ?? member.Thread.UpdatedAt);
    }

    private static string? GetMetadataString(
        IReadOnlyDictionary<string, object> metadata,
        string key)
        => metadata.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static Dictionary<string, object>? ToObjectDictionary(
        IReadOnlyDictionary<string, object?>? values)
        => values is null
            ? null
            : values
                .Where(static pair => pair.Value is not null)
                .ToDictionary(
                    static pair => pair.Key,
                    static pair => pair.Value!,
                    StringComparer.Ordinal);

    private static void ApplyMetadata(
        Dictionary<string, object> target,
        IReadOnlyDictionary<string, object?>? update)
    {
        if (update is null)
        {
            return;
        }

        foreach (var pair in update)
        {
            if (pair.Value is null)
            {
                target.Remove(pair.Key);
            }
            else
            {
                target[pair.Key] = pair.Value;
            }
        }
    }

    private static void ApplyThreadUpdate(
        Thread thread,
        AgentTuiThreadUpdate update)
    {
        if (update.Name is not null)
        {
            thread.Name = update.Name;
        }

        if (update.Description is not null)
        {
            thread.Description = update.Description;
        }

        if (update.Tags is not null)
        {
            thread.Tags = update.Tags.ToList();
        }

        ApplyMetadata(thread.Metadata, update.Metadata);
        thread.LastActivity = DateTime.UtcNow;
    }

    private static bool MatchesMetadata(
        IReadOnlyDictionary<string, object?>? source,
        IReadOnlyDictionary<string, object?> required)
    {
        if (source is null)
        {
            return false;
        }

        foreach (var pair in required)
        {
            if (!source.TryGetValue(pair.Key, out var value) ||
                !Equals(value?.ToString(), pair.Value?.ToString()))
            {
                return false;
            }
        }

        return true;
    }

    public async IAsyncEnumerable<AgentTuiEventBatch> ObserveAsync(
        AgentTuiExecutionTarget target,
        ThreadJournalCursor after,
        ThreadJournalCursor initialObservedCursor,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var scope = target.Scope;
        var cursor = after;
        var catchUpMode = after.SequenceNumber == 0
            ? AgentTuiEventDeliveryMode.Historical
            : AgentTuiEventDeliveryMode.CatchUp;
        var store = _agent.Runtime.SessionStore;
        if (store is null)
        {
            var signals = Channel.CreateUnbounded<AgentEvent>();
            using var subscription = _agent.Subscribe<AgentEvent>(
                new ThreadKey(scope.SessionId, scope.ThreadId),
                AgentEventHierarchy.ThreadAndDescendants,
                evt =>
            {
                signals.Writer.TryWrite(evt);
                return ValueTask.CompletedTask;
            });
            await foreach (var evt in signals.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return CreateDeliveryBatch([evt], AgentTuiEventDeliveryMode.Live, initialObservedCursor);
            }

            yield break;
        }

        var liveSignals = Channel.CreateUnbounded<AgentEvent>();
        using var liveSubscription = _agent.Subscribe<AgentEvent>(
            new ThreadKey(scope.SessionId, scope.ThreadId),
            AgentEventHierarchy.ThreadAndDescendants,
            evt =>
        {
            liveSignals.Writer.TryWrite(evt);
            return ValueTask.CompletedTask;
        });

        var thread = new ThreadKey(scope.SessionId, scope.ThreadId);
        var head = await store.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
        if (head is null)
            yield break;

        await foreach (var batch in store.ReadThreadEventsAsync(
            thread,
            new ThreadEventReadRequest(cursor, head.ThreadSequenceNumber),
            cancellationToken).ConfigureAwait(false))
        {
            var catchUp = batch.Events
                .Where(evt => evt.ThreadSequenceNumber <= initialObservedCursor.SequenceNumber)
                .ToArray();
            if (catchUp.Length > 0)
            {
                yield return CreateDeliveryBatch(catchUp, catchUpMode, initialObservedCursor);
                cursor = new ThreadJournalCursor(catchUp[^1].ThreadSequenceNumber);
            }

            var live = batch.Events
                .Where(evt => evt.ThreadSequenceNumber > initialObservedCursor.SequenceNumber)
                .ToArray();
            if (live.Length > 0)
            {
                yield return CreateDeliveryBatch(live, AgentTuiEventDeliveryMode.Live, initialObservedCursor);
                cursor = new ThreadJournalCursor(live[^1].ThreadSequenceNumber);
            }
        }

        await foreach (var evt in liveSignals.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var selectedThread = StringComparer.Ordinal.Equals(evt.SessionId, scope.SessionId) &&
                StringComparer.Ordinal.Equals(evt.ThreadId, scope.ThreadId);
            if (evt.ThreadSequenceNumber > 0 && selectedThread)
            {
                var liveHead = await store.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false);
                if (liveHead is null)
                    yield break;
            }
            if (evt.ThreadSequenceNumber > 0 && selectedThread &&
                evt.ThreadSequenceNumber <= head.ThreadSequenceNumber)
                continue;

            var first = evt.ThreadSequenceNumber > 0 && selectedThread
                ? new ThreadJournalCursor(evt.ThreadSequenceNumber)
                : cursor;
            yield return new AgentTuiEventBatch(
                [evt],
                AgentTuiEventDeliveryMode.Live,
                initialObservedCursor,
                first,
                first);
            if (evt.ThreadSequenceNumber > 0 && selectedThread)
                cursor = first;
        }
    }

    public async Task<AgentTuiSubmitResult> SubmitInputAsync(
        AgentTuiExecutionTarget target,
        AgentInputEvent input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(input);
        var scope = target.Scope;
        if (target is ControlledSubAgentTuiExecutionTarget controlled)
        {
            var controllerThread = new ThreadKey(controlled.ControllerScope.SessionId, controlled.ControllerScope.ThreadId);
            var childThread = new ThreadKey(controlled.ChildScope.SessionId, controlled.ChildScope.ThreadId);
            var subAgents = await _agent.SessionStore.GetSubAgentsAsync(controllerThread, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("subagent_controller_route_mismatch");
            // The target names the child by the controller's local id; the run names it by its thread.
            if (subAgents.FirstOrDefault(entry => entry.LocalId == controlled.LocalId) is not SubAgentAvailableChild { Child: var child })
                throw new InvalidOperationException("subagent_unknown");
            if (!string.Equals(child.ChildAgentId, controlled.ChildScope.AgentId, StringComparison.Ordinal) || child.ChildThread != childThread)
                throw new InvalidOperationException("subagent_route_mismatch");

            // The runtime checks that the controller is the child's parent or holds a grant for it.
            var result = await _agent.RunAsync(
                input with
                {
                    AgentId = controlled.ChildScope.AgentId,
                    SessionId = childThread.SessionId,
                    ThreadId = childThread.ThreadId
                },
                new AgentRunOptions { Controller = controllerThread },
                cancellationToken).ConfigureAwait(false);
            var submission = result as AgentInputResult.Control
                ?? throw new InvalidOperationException($"Controlled subagent input returned '{result.GetType().Name}'.");
            return new AgentTuiSubmitResult(
                submission.Disposition,
                submission.ThreadExecutionId,
                submission.ThreadExecutionId is { } id
                    ? new AgentTuiThreadExecution(
                        id, scope.AgentId, scope.SessionId, scope.ThreadId, "active", DateTimeOffset.UtcNow)
                    : null);
        }

        var registration = AgentInputDispatcher.GetBuiltInRegistration(input.GetType());
        if (registration.RoutingClass == AgentInputRoutingClass.ActiveControl)
        {
            var scopedControl = input with
            {
                AgentId = scope.AgentId,
                SessionId = scope.SessionId,
                ThreadId = scope.ThreadId
            };
            var result = await _agent.RunAsync(scopedControl, cancellationToken).ConfigureAwait(false);
            var (disposition, controlExecutionId) = result switch
            {
                AgentInputResult.Control control => (control.Disposition, control.ThreadExecutionId),
                AgentInputResult.Steered steered => (AgentInputDisposition.Accepted, steered.ThreadExecutionId),
                AgentInputResult.Completed completed => (AgentInputDisposition.Completed, completed.ThreadExecutionId),
                _ => throw new InvalidOperationException($"Unsupported input result '{result.GetType().Name}'.")
            };
            AgentTuiThreadExecution? current;
            lock (_gate)
                current = _activeExecution;
            return new AgentTuiSubmitResult(disposition, controlExecutionId, current);
        }

        // This token reserves the adapter's submission slot, not an execution identity.
        // The agent allocates and journals the execution identity when admitting work.
        var reservationId = Guid.NewGuid().ToString("N");
        var scopedInput = input with
        {
            AgentId = scope.AgentId,
            SessionId = scope.SessionId,
            ThreadId = scope.ThreadId
        };

        if (!TryReserveExecution(reservationId))
        {
            if (scopedInput is UserMessagesInputEvent)
                return await SendMessageToRunningThreadAsync(scope, scopedInput, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Thread '{scope.ThreadId}' in session '{scope.SessionId}' already has an active execution.");
        }

        try
        {
            var run = _agent.RunAsync(
                scopedInput,
                new AgentRunOptions { WhenBusy = AgentBusyBehavior.Reject },
                cancellationToken);
            var start = await run.Started.ConfigureAwait(false);
            if (start is not AgentRunStart.Started started)
            {
                throw new InvalidOperationException(start is AgentRunStart.Busy busy
                    ? $"Thread '{scope.ThreadId}' in session '{scope.SessionId}' already has an active execution '{busy.ActiveThreadExecutionId}'."
                    : "Admitted work has no execution identity.");
            }
            var executionId = started.ThreadExecutionId;
            var activeExecution = new AgentTuiThreadExecution(
                executionId, scope.AgentId, scope.SessionId, scope.ThreadId, "active", started.StartedAt);
            if (!ActivateReservedExecution(activeExecution, reservationId))
                throw new InvalidOperationException($"Thread execution '{executionId}' lost its reserved ownership before activation.");

            _ = CompleteSubmittedInputAsync(run, executionId, cancellationToken);
            return new AgentTuiSubmitResult(AgentInputDisposition.Started, executionId, activeExecution);
        }
        catch
        {
            ReleaseExecution(reservationId);
            throw;
        }
    }

    /// <summary>A message for a running thread joins its running turn, or starts the turn after it.</summary>
    private async Task<AgentTuiSubmitResult> SendMessageToRunningThreadAsync(
        AgentTuiRuntimeScope scope,
        AgentInputEvent message,
        CancellationToken cancellationToken)
    {
        var run = _agent.RunAsync(message, cancellationToken);
        var start = await run.Started.ConfigureAwait(false);
        if (start is AgentRunStart.Started started)
        {
            var next = new AgentTuiThreadExecution(
                started.ThreadExecutionId, scope.AgentId, scope.SessionId, scope.ThreadId, "active", started.StartedAt);
            lock (_gate)
                _activeExecution = next;
            _ = CompleteSubmittedInputAsync(run, started.ThreadExecutionId, cancellationToken);
            return new AgentTuiSubmitResult(AgentInputDisposition.Started, started.ThreadExecutionId, next);
        }

        var result = await run.ConfigureAwait(false);
        var steered = result as AgentInputResult.Steered
            ?? throw new InvalidOperationException($"A message for a running thread returned '{result.GetType().Name}'.");
        AgentTuiThreadExecution? current;
        lock (_gate)
            current = _activeExecution;
        return new AgentTuiSubmitResult(AgentInputDisposition.Accepted, steered.ThreadExecutionId, current);
    }

    public Task<AgentTuiSubmitResult> CancelExecutionAsync(
        AgentTuiRuntimeScope scope,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var control = _agent.CancelRuntimeExecution(threadExecutionId);
        AgentTuiThreadExecution? active;
        lock (_gate)
            active = _activeExecution;
        return Task.FromResult(new AgentTuiSubmitResult(
            control.Disposition,
            control.ThreadExecutionId,
            active));
    }

    private async Task CompleteSubmittedInputAsync(AgentRun run, string executionId, CancellationToken callerToken)
    {
        try
        {
            // Lifecycle facts belong to the agent's execution coordinator.
            await run.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            // A caller can cancel queued work before execution begins.
        }
        finally
        {
            ReleaseExecution(executionId);
        }
    }

    public async Task<ThreadContextUsage> EstimateContextUsageAsync(
        AgentTuiRuntimeScope scope,
        AgentRunConfig? runConfig = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var store = _agent.Runtime.SessionStore;
        var thread = store is null
            ? null
            : await store.ProjectThreadAsync(
                    scope.SessionId,
                    scope.ThreadId,
                    ThreadProjectionPurpose.ModelContext,
                    cancellationToken)
                .ConfigureAwait(false);
        if (thread is null)
        {
            return new ThreadContextUsage
            {
                SessionId = scope.SessionId,
                ThreadId = scope.ThreadId,
                Source = "thread-not-found"
            };
        }

        var estimator = new ThreadContextUsageEstimator();
        return await estimator.EstimateAsync(thread, runConfig ?? new AgentRunConfig(), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AgentRespondResult> AnswerRequestAsync(
        AgentTuiRuntimeScope scope,
        AgentEvent response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response is not IAgentResponseEvent responseEvent)
        {
            throw new ArgumentException("Response event must implement IAgentResponseEvent.", nameof(response));
        }

        return await _agent.TryAnswerRequestAsync(responseEvent, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AgentTuiThreadState> GetThreadStateAsync(
        AgentTuiRuntimeScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var store = _agent.Runtime.SessionStore;
        if (store is null)
        {
            return new AgentTuiThreadState(default, GetActiveExecution(), GetLivePendingRequests());
        }

        var head = await store.GetThreadEventHeadAsync(
            new ThreadKey(scope.SessionId, scope.ThreadId), cancellationToken).ConfigureAwait(false);
        if (head is null)
        {
            throw new InvalidOperationException(
                $"Thread '{scope.SessionId}/{scope.ThreadId}' does not have a durable journal.");
        }

        var activeExecution = GetActiveExecution();
        var journal = await store.CollectThreadEventsAsync(
            new ThreadKey(scope.SessionId, scope.ThreadId), cancellationToken).ConfigureAwait(false) ?? [];
        return new AgentTuiThreadState(
            head.Cursor,
            activeExecution,
            AgentRequestProjector.ProjectPending(journal, activeExecution?.ThreadExecutionId));
    }

    private IReadOnlyList<AgentEvent> GetLivePendingRequests()
        => _agent.EventCoordinator.GetPendingRequests()
            .Select(item => item.Request)
            .OfType<AgentEvent>()
            .ToArray();

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    private AgentTuiThreadExecution? GetActiveExecution()
    {
        lock (_gate)
        {
            if (_activeExecution is not { } active)
                return null;
            var operations = _agent.ListOperations()
                .Where(operation =>
                    operation.Address.SessionId == active.SessionId &&
                    operation.Address.ThreadId == active.ThreadId &&
                    (operation.OriginatingThreadExecutionId is null ||
                     operation.OriginatingThreadExecutionId == active.ThreadExecutionId))
                .Select(ToTuiOperation)
                .ToArray();
            return active with { Operations = operations };
        }
    }

    private static AgentTuiOperation ToTuiOperation(AgentOperationSnapshot operation) => new(
        operation.OperationId,
        operation.ProviderOperationId,
        operation.Name,
        operation.SourceKind.ToString().ToLowerInvariant(),
        operation.ProviderStatus.ToString().ToLowerInvariant(),
        operation.ObservationStatus.ToString().ToLowerInvariant(),
        operation.Control.Kind.ToString().ToLowerInvariant(),
        operation.Control.Capabilities.ToString().ToLowerInvariant(),
        operation.Control.HandleId,
        operation.Version,
        operation.RegisteredAt,
        operation.StartedAt,
        operation.UpdatedAt,
        operation.FinishedAt,
        operation.Completion?.Summary,
        operation.Completion?.ArtifactReferences,
        operation.Failure?.Code,
        operation.Failure?.Message,
        operation.Metadata);

    private bool TryReserveExecution(string executionId)
    {
        lock (_gate)
        {
            if (_activeExecution is not null || _reservedExecutionId is not null)
            {
                return false;
            }

            _reservedExecutionId = executionId;
            return true;
        }
    }

    private bool ActivateReservedExecution(AgentTuiThreadExecution activeExecution, string reservationId)
    {
        lock (_gate)
        {
            if (!string.Equals(_reservedExecutionId, reservationId, StringComparison.Ordinal) || _activeExecution is not null)
                return false;

            _reservedExecutionId = null;
            _activeExecution = activeExecution;
            return true;
        }
    }

    private void ReleaseExecution(string executionId)
    {
        lock (_gate)
        {
            if (string.Equals(_reservedExecutionId, executionId, StringComparison.Ordinal))
                _reservedExecutionId = null;
            if (string.Equals(_activeExecution?.ThreadExecutionId, executionId, StringComparison.Ordinal))
                _activeExecution = null;
        }
    }

    private static AgentTuiEventBatch CreateDeliveryBatch(
        IReadOnlyList<AgentEvent> events,
        AgentTuiEventDeliveryMode deliveryMode,
        ThreadJournalCursor initialObservedCursor) =>
        new(
            events,
            deliveryMode,
            initialObservedCursor,
            new ThreadJournalCursor(events[0].ThreadSequenceNumber),
            new ThreadJournalCursor(events[^1].ThreadSequenceNumber));
}
