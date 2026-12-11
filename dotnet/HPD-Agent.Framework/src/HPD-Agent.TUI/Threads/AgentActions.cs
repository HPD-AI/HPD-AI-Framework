using System.Text.Json;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.AI;

namespace HPD.Agent.TUI;

/// <summary>
/// The only writer to an <see cref="AgentThread"/>: submits input, cancels, answers requests and changes the thread
/// shown. Service calls run off the dispatcher. Expected failures come back as results, not exceptions.
/// </summary>
public sealed class AgentActions
{
    private const string TitleKey = "title";
    private readonly AgentThread _thread;

    internal AgentActions(AgentThread thread) => _thread = thread;

    /// <summary>
    /// Run settings applied to every submit, under the settings passed to the call (layered with
    /// <see cref="AgentRunConfig.Layer"/>).
    /// </summary>
    public AgentRunConfig? RunConfig { get; set; }

    /// <summary>Sends a user message. A draft thread's session and thread are created first.</summary>
    /// <param name="text">The message.</param>
    /// <param name="runConfig">Run settings for this message, layered over <see cref="RunConfig"/>.</param>
    /// <param name="cancellationToken">Cancels the submission; a started run keeps going.</param>
    public Task<AgentServiceResult<InputSubmissionDto>> SubmitAsync(
        string text,
        AgentRunConfig? runConfig = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return SubmitAsync([new TextContent(text)], runConfig, cancellationToken);
    }

    /// <summary>Sends a user message made of <paramref name="content"/>. A draft thread's session and thread are created first.</summary>
    /// <param name="content">The message content.</param>
    /// <param name="runConfig">Run settings for this message, layered over <see cref="RunConfig"/>.</param>
    /// <param name="cancellationToken">Cancels the submission; a started run keeps going.</param>
    public Task<AgentServiceResult<InputSubmissionDto>> SubmitAsync(
        IReadOnlyList<AIContent> content,
        AgentRunConfig? runConfig = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Count == 0)
            throw new ArgumentException("A message needs content.", nameof(content));
        return OffDispatcher(async () =>
        {
            var key = await _thread.EnsureThreadAsync(cancellationToken).ConfigureAwait(false);
            if (key.Status != AgentServiceStatus.Success)
                return AgentResults.Fail<ThreadKey, InputSubmissionDto>(key);

            AgentRunConfig? layered;
            try
            {
                layered = RunConfig is null && runConfig is null ? null : AgentRunConfig.Layer(RunConfig, runConfig);
            }
            catch (AgentRunConfigurationException exception)
            {
                return AgentServiceResult<InputSubmissionDto>.Validation(exception.Code, exception.Message);
            }

            return await SubmitInputAsync(key.Value, new UserMessagesInputEvent
            {
                Messages = [new ChatMessage(ChatRole.User, content.ToList())],
                AgentId = _thread.Target.AgentId,
                RunConfig = layered
            }, cancellationToken).ConfigureAwait(false);
        });
    }

    /// <summary>Cancels the thread's running execution and waits until it has ended.</summary>
    /// <param name="cancellationToken">Stops waiting; the cancellation still applies.</param>
    public Task<AgentServiceResult<ThreadExecutionCancellationDto>> CancelAsync(CancellationToken cancellationToken = default)
        => OffDispatcher(async () =>
        {
            if (_thread.Key is not { } key)
                return AgentServiceResult<ThreadExecutionCancellationDto>.Validation("NotRunning", "The thread has not started.");
            var state = await _thread.Services.Streaming
                .GetThreadStateAsync(key.SessionId, key.ThreadId, cancellationToken)
                .ConfigureAwait(false);
            if (state.Status != AgentServiceStatus.Success || state.Value is null)
                return AgentResults.Fail<ThreadRuntimeStateDto, ThreadExecutionCancellationDto>(state);
            if (state.Value.ActiveExecution is not { } active)
                return AgentServiceResult<ThreadExecutionCancellationDto>.Validation("NotRunning", "No execution is running on the thread.");
            return await _thread.Services.ThreadExecutions
                .CancelExecutionAsync(key.SessionId, key.ThreadId, active.ThreadExecutionId, cancellationToken)
                .ConfigureAwait(false);
        });

    /// <summary>Answers a request.</summary>
    /// <param name="response">The answer, such as a <see cref="PermissionResponseEvent"/>.</param>
    /// <param name="asker">
    /// The thread that raised the request (<see cref="AgentEventContext.Thread"/>); null for this thread.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<AgentServiceResult<AgentRespondResult>> AnswerAsync(
        IAgentResponseEvent response,
        ThreadKey? asker = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response is not AgentEvent)
            throw new ArgumentException("A response must be an agent event.", nameof(response));
        return OffDispatcher(async () =>
        {
            if ((asker ?? _thread.Key) is not { } target)
                return AgentServiceResult<AgentRespondResult>.Validation("NoThread", "The thread has not started.");
            return await Guard(() => _thread.Services.MiddlewareResponses.AnswerRequestAsync(
                    target.SessionId, target.ThreadId, response, cancellationToken))
                .ConfigureAwait(false);
        });
    }

    /// <summary>Compacts the thread's history at its current head with a summary.</summary>
    /// <param name="cancellationToken">Cancels the submission.</param>
    public Task<AgentServiceResult<InputSubmissionDto>> CompactAsync(CancellationToken cancellationToken = default)
        => CompactAsync(new ThreadCompactionRequest
        {
            Compaction = new CompactionSpecification
            {
                Point = new CompactAtCurrentHead(),
                Strategy = new SummarizingCompaction()
            }
        }, cancellationToken);

    /// <summary>Compacts the thread's history as <paramref name="request"/> says.</summary>
    /// <param name="request">What to compact and how.</param>
    /// <param name="cancellationToken">Cancels the submission.</param>
    public Task<AgentServiceResult<InputSubmissionDto>> CompactAsync(
        ThreadCompactionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return OffDispatcher(async () =>
        {
            if (_thread.Key is not { } key)
                return AgentServiceResult<InputSubmissionDto>.Validation("NoThread", "The thread has not started.");
            return await SubmitInputAsync(key, new CompactThreadInputEvent
            {
                Request = request,
                AgentId = _thread.Target.AgentId
            }, cancellationToken).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Creates a thread and shows it. It is created in the current session, or in a new session when the thread is
    /// a draft.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<AgentServiceResult<ThreadDto>> NewThreadAsync(CancellationToken cancellationToken = default)
        => OffDispatcher(async () =>
        {
            var current = _thread.Target;
            var created = current.SessionId is { } sessionId
                ? await _thread.Services.Threads.CreateThreadAsync(
                        sessionId,
                        new CreateThreadRequest(Guid.NewGuid().ToString("N"), null, null, null),
                        cancellationToken)
                    .ConfigureAwait(false)
                : await _thread.CreateSessionThreadAsync(cancellationToken).ConfigureAwait(false);
            if (created.Status != AgentServiceStatus.Success || created.Value is not { } thread)
                return created;
            var switched = await _thread.SwitchAsync(
                    ThreadTarget.Existing(thread.SessionId, thread.Id, current.AgentId),
                    cancellationToken)
                .ConfigureAwait(false);
            return switched.Status == AgentServiceStatus.Success ? created : AgentResults.Fail<ThreadDto>(switched);
        });

    /// <summary>Forks the thread and shows the fork.</summary>
    /// <param name="atMessageId">
    /// The last message the fork keeps; null keeps every message up to the latest one this thread has shown.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<AgentServiceResult<ThreadForkResultDto>> ForkAsync(
        string? atMessageId = null,
        CancellationToken cancellationToken = default)
        => OffDispatcher(async () =>
        {
            var current = _thread.Target;
            if (current.Key is not { } key)
                return AgentServiceResult<ThreadForkResultDto>.Validation("NoThread", "The thread has not started.");
            var forked = await _thread.Services.Threads.ForkThreadAsync(
                    key.SessionId,
                    key.ThreadId,
                    new ForkThreadRequest(
                        NewThreadId: null,
                        FromMessageId: atMessageId ?? _thread.LastMessageId,
                        Name: null,
                        Description: null,
                        Tags: null,
                        AgentId: current.AgentId),
                    cancellationToken)
                .ConfigureAwait(false);
            if (forked.Status != AgentServiceStatus.Success || forked.Value is not { } fork)
                return forked;
            var switched = await _thread.SwitchAsync(
                    ThreadTarget.Existing(fork.Target.SessionId, fork.Target.Id, current.AgentId),
                    cancellationToken)
                .ConfigureAwait(false);
            return switched.Status == AgentServiceStatus.Success ? forked : AgentResults.Fail<ThreadForkResultDto>(switched);
        });

    /// <summary>Sets the session's title (its <c>title</c> metadata).</summary>
    /// <param name="title">The title.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The updated session; null when the thread is a draft or the session no longer exists.</returns>
    public Task<SessionDto?> RenameSessionAsync(string title, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return OffDispatcher(async () =>
        {
            if (_thread.Target.SessionId is not { } sessionId)
                return null;
            return await _thread.Services.Sessions.UpdateSessionAsync(
                    sessionId,
                    new UpdateSessionRequest(new Dictionary<string, object?> { [TitleKey] = title }),
                    cancellationToken)
                .ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Shows another thread. Observation restarts, and mapped transcripts start a new history epoch and load the
    /// thread's history again.
    /// </summary>
    /// <param name="target">The thread to show.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<AgentServiceResult> NavigateAsync(ThreadTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return OffDispatcher(() => _thread.SwitchAsync(target, cancellationToken));
    }

    private Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
        ThreadKey key,
        AgentInputEvent input,
        CancellationToken cancellationToken)
        => Guard(() => _thread.Services.Streaming.SubmitInputAsync(key.SessionId, key.ThreadId, input, cancellationToken));

    // Run-configuration and input-codec refusals are expected failures; report them as results.
    private static async Task<AgentServiceResult<T>> Guard<T>(Func<Task<AgentServiceResult<T>>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (AgentRunConfigurationException exception)
        {
            return AgentServiceResult<T>.Validation(exception.Code, exception.Message);
        }
        catch (JsonException exception)
        {
            return AgentServiceResult<T>.Validation("InvalidInput", exception.Message);
        }
        catch (NotSupportedException exception)
        {
            return AgentServiceResult<T>.Validation("UnsupportedInput", exception.Message);
        }
    }

    // Service calls do in-process work before their first await; keep it off the dispatcher.
    private Task<T> OffDispatcher<T>(Func<Task<T>> call)
        => _thread.Dispatcher.CheckAccess() ? Task.Run(call) : call();
}
