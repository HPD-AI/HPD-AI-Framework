using System.Text.Json;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Serialization;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Streaming over the server's <c>/inputs</c>, <c>/state</c>, <c>/events</c> and <c>/context-usage</c> routes.</summary>
internal sealed class RemoteAgentStreamingService(RemoteContext context) : IAgentStreamingService
{
    public async Task<AgentServiceResult<IThreadSetObservation>> ObserveThreadEventsAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default)
    {
        if (Validate<IThreadSetObservation>(anchor, hierarchy) is { } refused)
            return refused;

        // The stream opens when it is read; the thread is checked now so a missing one is answered here, as in-process.
        var thread = await context.SendAsync<HPD.Agent.Hosting.Data.ThreadDto>(
                HttpMethod.Get, RemoteAgentThreadService.ThreadPath(anchor.SessionId, anchor.ThreadId), null, null, cancellationToken)
            .ConfigureAwait(false);
        if (thread.Status != AgentServiceStatus.Success)
            return new AgentServiceResult<IThreadSetObservation>(
                thread.Status, default, thread.ErrorCode, thread.ErrorMessage, thread.ErrorMessages) { Errors = thread.Errors };

        return AgentServiceResult<IThreadSetObservation>.Success(new RemoteThreadSetObservation(context, anchor, hierarchy));
    }

    public async Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        // The in-process service refuses a reserved or unknown input before anything else; the compositions are the
        // same digest, so it is answered here without sending an envelope the server could not read back.
        if (!context.InputCodec.IsPublic(input))
            return AgentServiceResult<InputSubmissionDto>.Validation(
                "InternalInput", "This input is reserved for the internal runtime.");
        using var envelope = JsonDocument.Parse(context.InputCodec.Serialize(input));
        return await context.SendAsync<InputSubmissionDto>(
                HttpMethod.Post,
                RemoteAgentThreadService.ThreadPath(sessionId, threadId) + "/inputs",
                null,
                envelope.RootElement.Clone(),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default)
    {
        if (Validate<ThreadRuntimeStateDto>(anchor, hierarchy) is { } refused)
            return refused;

        var result = await context.SendAsync<JsonElement>(
                HttpMethod.Get,
                RemoteAgentThreadService.ThreadPath(anchor.SessionId, anchor.ThreadId) + "/state",
                new Dictionary<string, string?> { ["hierarchy"] = RemoteThreadSetObservation.HierarchyName(hierarchy) },
                null,
                cancellationToken,
                replaySafe: true)
            .ConfigureAwait(false);
        if (result.Status != AgentServiceStatus.Success)
            return new AgentServiceResult<ThreadRuntimeStateDto>(
                result.Status, default, result.ErrorCode, result.ErrorMessage, result.ErrorMessages) { Errors = result.Errors };

        var state = result.Value;
        var observed = RemoteThreadSetObservation.Property(state, "observedCursor")
            .Deserialize(context.Info<ThreadJournalCursor>());
        ThreadExecutionDto? active = RemoteThreadSetObservation.TryProperty(state, "activeExecution", out var activeElement) &&
            activeElement.ValueKind == JsonValueKind.Object
                ? activeElement.Deserialize(context.Info<ThreadExecutionDto>())
                : null;
        var pending = new List<PendingAgentRequestDto>();
        foreach (var item in RemoteThreadSetObservation.Property(state, "pendingRequests").EnumerateArray())
        {
            pending.Add(new PendingAgentRequestDto(
                context.EventCodec.DeserializeEvent(RemoteThreadSetObservation.Property(item, "request").GetRawText()),
                RemoteThreadSetObservation.Property(item, "createdAt").GetDateTimeOffset(),
                RemoteThreadSetObservation.Key(RemoteThreadSetObservation.Property(item, "thread"))));
        }
        return AgentServiceResult<ThreadRuntimeStateDto>.Success(new ThreadRuntimeStateDto(observed, active, pending));
    }

    public Task<AgentServiceResult<ThreadContextUsage>> EstimateContextUsageAsync(
        string sessionId,
        string threadId,
        AgentRunConfig? runConfig,
        CancellationToken cancellationToken = default)
    {
        // The server reads the run configuration with the provider-aware serializer, so it is written with it.
        var body = runConfig is null
            ? JsonDocument.Parse("{}").RootElement
            : JsonSerializer.SerializeToElement(
                new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["runConfig"] = context.Body(runConfig)
                },
                context.Info<Dictionary<string, JsonElement>>());
        return context.SendAsync<ThreadContextUsage>(
            HttpMethod.Post,
            RemoteAgentThreadService.ThreadPath(sessionId, threadId) + "/context-usage",
            null,
            body,
            cancellationToken);
    }

    public AgentInputEvent ApplyRouteScope(
        AgentInputEvent input,
        string sessionId,
        string threadId,
        string? threadExecutionId = null)
    {
        return input with
        {
            SessionId = sessionId,
            ThreadId = threadId,
            ThreadExecutionId = threadExecutionId ?? input.ThreadExecutionId
        };
    }

    private static AgentServiceResult<T>? Validate<T>(ThreadKey anchor, AgentEventHierarchy hierarchy)
    {
        if (string.IsNullOrWhiteSpace(anchor.SessionId) || string.IsNullOrWhiteSpace(anchor.ThreadId))
            return AgentServiceResult<T>.Validation("InvalidThreadKey", "A complete non-empty session/thread key is required.");
        if (hierarchy is < AgentEventHierarchy.ExactThread or > AgentEventHierarchy.ThreadAndDescendants)
            return AgentServiceResult<T>.Validation(
                "InvalidEventHierarchy", $"Unknown agent event hierarchy value '{(int)hierarchy}'.");
        return null;
    }
}
