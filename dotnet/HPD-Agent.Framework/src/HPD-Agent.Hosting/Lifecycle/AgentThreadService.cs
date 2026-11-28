using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Extensions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentThreadService : IAgentThreadService
{
    private readonly HPDAgentHost _host;

    public AgentThreadService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    private async Task<bool> CanResolveAgentAsync(string agentId, CancellationToken cancellationToken) =>
        await _host.Agent.Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false) is not null;

    public async Task<AgentServiceResult<IReadOnlyList<ThreadDto>>> ListThreadsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (await _host.Store.LoadSessionAsync(sessionId, cancellationToken) == null)
            return AgentServiceResult<IReadOnlyList<ThreadDto>>.NotFound;

        var threads = await _host.Store.CollectThreadDescriptorsAsync(
            sessionId,
            cancellationToken: cancellationToken);
        var childCounts = CountDirectForks(threads);
        var dtos = threads
            .Select(thread => thread.ToDto(childCounts.GetValueOrDefault(thread.Key.ThreadId)))
            .ToList();

        return AgentServiceResult<IReadOnlyList<ThreadDto>>.Success(dtos);
    }

    public async Task<AgentServiceResult<ThreadGraphDto>> GetThreadGraphAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var graph = await _host.Agent.GetThreadGraphAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (graph is null)
            return AgentServiceResult<ThreadGraphDto>.NotFound;

        var threads = graph.Threads;
        var childCounts = CountDirectForks(threads);
        var dtos = threads
            .Select(thread => thread.ToDto(childCounts.GetValueOrDefault(thread.Key.ThreadId)))
            .ToList();
        var forkGroups = graph.ForkGroups.Select(ToDto).ToArray();
        var runtimeChildren = BuildDescriptorRuntimeChildren(threads);

        return AgentServiceResult<ThreadGraphDto>.Success(new ThreadGraphDto(dtos, forkGroups, runtimeChildren));
    }

    public async Task<AgentServiceResult<IReadOnlyList<SubAgentDto>>> ListSubAgentsAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var parent = new ThreadKey(sessionId, threadId);
        if (await _host.Store.GetThreadAsync(parent, cancellationToken).ConfigureAwait(false) is null)
            return AgentServiceResult<IReadOnlyList<SubAgentDto>>.NotFound;
        var entries = await _host.Store.GetSubAgentsAsync(parent, cancellationToken).ConfigureAwait(false);
        if (entries is null)
            return AgentServiceResult<IReadOnlyList<SubAgentDto>>.NotFound;
        var results = new List<SubAgentDto>();
        foreach (var entry in entries)
        {
            var child = (entry as SubAgentAvailableChild)?.Child;
            // The listed model is the child's current definition, falling back to the runtime's client.
            var chat = child is null
                ? null
                : (await _host.Agent.Definitions.GetAsync(child.ChildAgentId, cancellationToken).ConfigureAwait(false))
                    ?.Config.Clients.Chat ?? _host.Agent.Config?.Clients.Chat;
            var descriptor = child?.ChildThread is { } route
                ? await _host.Store.GetThreadAsync(route, cancellationToken).ConfigureAwait(false)
                : null;
            results.Add(new SubAgentDto(
                entry.LocalId.Value, entry.RoleName, entry.Availability, child?.ChildAgentId,
                child?.ChildThread.SessionId, child?.ChildThread.ThreadId,
                child is null ? null : (await _host.Agent.Executions.GetActivityAsync(child.ChildThread, cancellationToken).ConfigureAwait(false)).Status, descriptor?.MessageCount ?? 0,
                (entry as SubAgentChildTombstone)?.Reason,
                chat?.Provider?.Key,
                chat?.ModelName));
        }
        return AgentServiceResult<IReadOnlyList<SubAgentDto>>.Success(results);
    }

    public async Task<AgentServiceResult<ThreadDto>> GetThreadAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var thread = await _host.Store.GetThreadAsync(
            new ThreadKey(sessionId, threadId), cancellationToken);
        if (thread is null)
            return AgentServiceResult<ThreadDto>.NotFound;

        var descriptors = await _host.Store.CollectThreadDescriptorsAsync(
            sessionId,
            cancellationToken: cancellationToken);
        var totalForks = descriptors.Count(candidate =>
            StringComparer.Ordinal.Equals(candidate.Fork?.SourceThreadId, threadId));
        return AgentServiceResult<ThreadDto>.Success(thread.ToDto(totalForks));
    }

    public async Task<AgentServiceResult<ThreadDto>> CreateThreadAsync(
        string agentId,
        string sessionId,
        CreateThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await _host.Store.LoadSessionAsync(sessionId, cancellationToken) == null)
            return AgentServiceResult<ThreadDto>.NotFound;
        if (!await CanResolveAgentAsync(agentId, cancellationToken).ConfigureAwait(false))
            return AgentServiceResult<ThreadDto>.NotFound;

        var threadId = string.IsNullOrWhiteSpace(request.ThreadId)
            ? Guid.NewGuid().ToString()
            : request.ThreadId;

        if (await _host.Store.GetThreadAsync(
                new ThreadKey(sessionId, threadId), cancellationToken).ConfigureAwait(false) != null)
            return AgentServiceResult<ThreadDto>.Conflict;

        await _host.Store.CreateThreadAsync(
                sessionId,
                threadId,
                request.Name ?? threadId,
                request.Description,
                request.Tags,
                request.Metadata,
                cancellationToken)
            .ConfigureAwait(false);

        var descriptor = await _host.Store.GetThreadAsync(
                new ThreadKey(sessionId, threadId), cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Thread '{threadId}' not found after creation.");

        return AgentServiceResult<ThreadDto>.Success(descriptor.ToDto());
    }

    public async Task<AgentServiceResult<ThreadForkResultDto>> ForkThreadAsync(
        string agentId,
        string sessionId,
        string threadId,
        ForkThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await _host.Store.LoadSessionAsync(sessionId, cancellationToken) == null)
            return AgentServiceResult<ThreadForkResultDto>.NotFound;
        if (!await CanResolveAgentAsync(agentId, cancellationToken).ConfigureAwait(false))
            return AgentServiceResult<ThreadForkResultDto>.NotFound;

        if (await _host.Store.GetThreadAsync(
                new ThreadKey(sessionId, threadId), cancellationToken).ConfigureAwait(false) == null)
            return AgentServiceResult<ThreadForkResultDto>.NotFound;

        var newThreadId = string.IsNullOrWhiteSpace(request.NewThreadId)
            ? Guid.NewGuid().ToString()
            : request.NewThreadId;

        ThreadForkResult forkResult;
        try
        {
            forkResult = await _host.Agent.ForkThreadAsync(
                sessionId,
                threadId,
                newThreadId,
                request.FromMessageId,
                new ThreadForkOptions
                {
                    Metadata = request.Metadata,
                    Compaction = request.Compaction ?? new InheritThreadForkCompaction(),
                    SubAgents = request.SubAgents,
                    OperationId = request.OperationId,
                    AgentId = agentId
                },
                cancellationToken);
        }
        catch (MessageNotPresentOnThreadException ex)
        {
            return AgentServiceResult<ThreadForkResultDto>.Validation(
                "ForkMessageNotPresent",
                ex.Message);
        }

        var newThread = await _host.Store.UpdateThreadAsync(
                sessionId,
                newThreadId,
                string.IsNullOrEmpty(request.Name) ? null : request.Name,
                string.IsNullOrEmpty(request.Description) ? null : request.Description,
                request.Tags is { Count: > 0 } ? request.Tags : null,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Thread '{newThreadId}' not found after fork.");

        return AgentServiceResult<ThreadForkResultDto>.Success(new ThreadForkResultDto(
            forkResult.OperationId,
            newThread.ToDto(sessionId),
            forkResult.SourceBoundary.SequenceNumber,
            forkResult.SubAgentPolicy,
            forkResult.Status,
            forkResult.Children));
    }

    public async Task<AgentServiceResult<ThreadDto>> UpdateThreadAsync(
        string sessionId,
        string threadId,
        UpdateThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        var thread = await _host.Store.UpdateThreadAsync(
            sessionId,
            threadId,
            request.Name,
            request.Description,
            request.Tags,
            request.Metadata,
            cancellationToken).ConfigureAwait(false);
        return thread is null
            ? AgentServiceResult<ThreadDto>.NotFound
            : AgentServiceResult<ThreadDto>.Success(thread.ToDto(sessionId));
    }

    public async Task<AgentServiceResult> DeleteThreadAsync(
        string sessionId,
        string threadId,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        var thread = await _host.Store.ProjectThreadAsync(sessionId, threadId, ThreadProjectionPurpose.ThreadHistory, cancellationToken)
            .ConfigureAwait(false);
        if (thread == null)
            return AgentServiceResult.NotFound;

        if (thread.ChildThreads.Count > 0)
        {
            if (!recursive)
            {
                return AgentServiceResult.Validation(
                    "HasChildren",
                    $"Cannot delete thread with {thread.ChildThreads.Count} child threads. " +
                    $"Use ?recursive=true to delete the entire subtree, or delete children first: " +
                    $"{string.Join(", ", thread.ChildThreads)}");
            }

            if (!_host.Options.AllowRecursiveThreadDelete)
            {
                return AgentServiceResult.Validation(
                    "RecursiveDeleteDisabled",
                    "Recursive thread deletion is not enabled on this server. " +
                    "Set AllowRecursiveThreadDelete = true in the host's transport options to enable it.");
            }
        }

        try
        {
            await _host.Agent.DeleteThreadAsync(sessionId, threadId, recursive, cancellationToken).ConfigureAwait(false);
            return AgentServiceResult.Success;
        }
        catch (KeyNotFoundException)
        {
            return AgentServiceResult.NotFound;
        }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("thread_execution_active", StringComparison.Ordinal))
        {
            return AgentServiceResult.Conflict;
        }
    }

    private static Dictionary<string, int> CountDirectForks(IReadOnlyList<ThreadDescriptor> threads)
        => threads
            .Where(thread => thread.Fork is not null)
            .GroupBy(thread => thread.Fork!.SourceThreadId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

    private static ThreadForkGroupDto ToDto(ThreadForkGroup group)
        => new(
            group.Id,
            group.SourceThreadId,
            group.ForkedAtMessageId,
            group.ForkedAtMessageIndex,
            group.ChoiceMessageIndex,
            group.Members.Select(member => new ThreadForkGroupMemberDto(
                member.Thread.Key.ThreadId,
                member.Thread.Name ?? member.Thread.Key.ThreadId,
                member.Index,
                member.IsSource,
                member.ChoiceMessageId,
                member.ChoiceMessageIndex,
                member.Thread.MessageCount,
                member.Thread.CreatedAt.UtcDateTime,
                member.Thread.UpdatedAt.UtcDateTime)).ToArray());

    private static IReadOnlyList<ThreadRuntimeChildDto> BuildDescriptorRuntimeChildren(
        IReadOnlyList<ThreadDescriptor> threads)
        => threads
            .Where(thread => thread.RuntimeChild is not null ||
                thread.Kind != ThreadKind.MainAgent ||
                thread.Visibility == ThreadVisibility.Hidden)
            .OrderBy(thread => thread.RuntimeChild?.ParentThreadId, StringComparer.Ordinal)
            .ThenBy(thread => thread.CreatedAt)
            .ThenBy(thread => thread.Key.ThreadId, StringComparer.Ordinal)
            .Select(thread => new ThreadRuntimeChildDto(
                thread.Key.ThreadId,
                thread.Key.SessionId,
                thread.RuntimeChild?.ParentSessionId ?? thread.Key.SessionId,
                thread.RuntimeChild?.ParentThreadId ?? thread.Fork?.SourceThreadId ?? string.Empty,
                thread.Name ?? thread.Key.ThreadId,
                thread.Kind,
                thread.Visibility,
                thread.RuntimeChild?.SubAgentName,
                MetadataString(thread.Metadata, "subAgentId"),
                thread.RuntimeChild?.InvocationId,
                thread.RuntimeChild?.SubAgentSourceKind,
                thread.RuntimeChild?.ParentToolCallId,
                thread.RuntimeChild?.ContextPolicy,
                thread.RuntimeChild?.Status,
                thread.MessageCount,
                thread.CreatedAt.UtcDateTime,
                thread.UpdatedAt.UtcDateTime))
            .ToArray();

    private static string? MetadataString(IReadOnlyDictionary<string, object> metadata, string key) =>
        metadata.TryGetValue(key, out var value)
            ? value switch
            {
                string text => text,
                System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } element => element.GetString(),
                _ => null
            }
            : null;
}
