using System.Text.Json;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Permissions;
using Microsoft.Extensions.AI;
using TextContent = Microsoft.Extensions.AI.TextContent;

namespace HPD.Agent.TUI.Threads;

/// <summary>
/// The only writer to an <see cref="AgentThread"/>: submits input, cancels, answers requests and changes the thread
/// shown. Service calls run off the dispatcher; results complete on it, after the events applied before them.
/// Expected failures come back as results, not exceptions.
/// </summary>
public sealed class AgentActions
{
    private readonly AgentThread _thread;

    internal AgentActions(AgentThread thread) => _thread = thread;

    /// <summary>
    /// Run settings applied to every submit, under the settings passed to the call (layered with
    /// <see cref="AgentRunConfig.Layer"/>).
    /// </summary>
    public AgentRunConfig? RunConfig { get; set; }

    /// <summary>
    /// Sends a user message, shown at once as an optimistic message until the runtime's own replaces it. A draft
    /// thread's session and thread are created first. While an execution runs, the message joins it.
    /// </summary>
    /// <param name="text">The message.</param>
    /// <param name="runConfig">Run settings for this message, layered over <see cref="RunConfig"/>.</param>
    /// <param name="cancellationToken">Cancels the submission; a started run keeps going.</param>
    /// <returns>
    /// The submission; a validation failure with code <c>RequestPending</c> while a request waits for an answer.
    /// </returns>
    public Task<AgentServiceResult<InputSubmissionDto>> SubmitAsync(
        string text,
        AgentRunConfig? runConfig = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return SubmitAsync([new TextContent(text)], runConfig, null, cancellationToken);
    }

    /// <summary>Sends a user message made of <paramref name="content"/>. See <see cref="SubmitAsync(string, AgentRunConfig?, CancellationToken)"/>.</summary>
    /// <param name="content">The message content.</param>
    /// <param name="runConfig">Run settings for this message, layered over <see cref="RunConfig"/>.</param>
    /// <param name="additionalProperties">Properties the message carries, such as a quoted passage.</param>
    /// <param name="cancellationToken">Cancels the submission; a started run keeps going.</param>
    public Task<AgentServiceResult<InputSubmissionDto>> SubmitAsync(
        IReadOnlyList<AIContent> content,
        AgentRunConfig? runConfig = null,
        AdditionalPropertiesDictionary? additionalProperties = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Count == 0)
            throw new ArgumentException("A message needs content.", nameof(content));
        var contents = content.ToArray();
        return Complete(async () =>
        {
            var clientInputId = "client:user:" + Guid.NewGuid().ToString("N");
            var admitted = await _thread.RunOnDispatcherAsync(() =>
            {
                var projection = _thread.Projection;
                if (projection.TextSubmission.Reason == TextSubmissionBlockedReason.RuntimeRequest)
                    return (Blocked: true, RunningAgent: (string?)null);
                // Sending again is how a user gets past an error: it clears.
                projection.ClearError();
                projection.AddOptimisticUserMessage(clientInputId, contents, additionalProperties);
                var running = projection.Execution is { Status: ThreadExecutionViewStatus.Active } active ? active.AgentId : null;
                return (Blocked: false, RunningAgent: running);
            }).ConfigureAwait(false);
            if (admitted.Blocked)
            {
                return AgentServiceResult<InputSubmissionDto>.Validation(
                    "RequestPending", "A request waits for an answer; answer it before sending a message.");
            }

            var result = await SubmitMessageAsync(contents, additionalProperties, runConfig, clientInputId, admitted.RunningAgent, cancellationToken)
                .ConfigureAwait(false);
            if (result.Status != AgentServiceStatus.Success)
                await _thread.RunOnDispatcherAsync(() => _thread.Projection.RemoveOptimisticUserMessage(clientInputId)).ConfigureAwait(false);
            return result;
        });
    }

    /// <summary>Stops the thread's running execution: submits a cancel input to the thread.</summary>
    /// <param name="reason">Why, recorded with the cancellation.</param>
    /// <param name="cancellationToken">Cancels the submission.</param>
    public Task<AgentServiceResult<InputSubmissionDto>> CancelAsync(
        string? reason = null,
        CancellationToken cancellationToken = default)
        => Complete(async () =>
        {
            if (_thread.Key is not { } key)
                return AgentServiceResult<InputSubmissionDto>.Validation("NoThread", "The thread has not started.");
            var running = await _thread.RunOnDispatcherAsync(() =>
                _thread.Projection.Execution is { Status: ThreadExecutionViewStatus.Active } active ? active.AgentId : null).ConfigureAwait(false);
            return await SubmitInputAsync(key, new CancelInputEvent
            {
                Reason = reason,
                AgentId = running ?? _thread.Target.AgentId
            }, cancellationToken).ConfigureAwait(false);
        });

    /// <summary>
    /// Answers a request. The answer goes to the thread that asked: <paramref name="asker"/>, else the thread of the
    /// pending request with the answer's id, else this thread.
    /// </summary>
    /// <param name="response">The answer, such as a <see cref="PermissionResponseEvent"/>.</param>
    /// <param name="asker">The thread that raised the request, when known.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<AgentServiceResult<AgentRespondResult>> AnswerAsync(
        IAgentResponseEvent response,
        ThreadKey? asker = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response is not AgentEvent)
            throw new ArgumentException("A response must be an agent event.", nameof(response));
        return Complete(async () =>
        {
            var target = asker ?? await _thread.RunOnDispatcherAsync(() =>
                _thread.Projection.FindRequest(response.RequestId)?.Thread).ConfigureAwait(false) ?? _thread.Key;
            if (target is not { } thread)
                return AgentServiceResult<AgentRespondResult>.Validation("NoThread", "The thread has not started.");
            return await Guard(() => _thread.Services.MiddlewareResponses.AnswerRequestAsync(
                    thread.SessionId, thread.ThreadId, response, cancellationToken))
                .ConfigureAwait(false);
        });
    }

    /// <summary>Allows a pending permission with one of its Allow choices.</summary>
    /// <param name="requestId">The permission's id.</param>
    /// <param name="choiceId">The Allow choice; null for the first one.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>NotFound when no permission with the id is pending.</returns>
    /// <exception cref="InvalidOperationException">The permission declares no matching Allow choice.</exception>
    public Task<AgentServiceResult<AgentRespondResult>> ApproveAsync(
        string requestId,
        string? choiceId = null,
        CancellationToken cancellationToken = default)
        => AnswerPendingAsync<PermissionRuntimeRequest>(requestId, request =>
        {
            var choice = request.Request.Choices.FirstOrDefault(candidate => candidate.Kind == PermissionDecisionKind.Allow &&
                (choiceId is null || candidate.Id == choiceId)) ?? throw new InvalidOperationException("No matching declared Allow choice.");
            return new PermissionResponseEvent(request.Id, request.Request.SourceName, choice.Id);
        }, cancellationToken);

    /// <summary>Denies a pending permission with its Deny choice.</summary>
    /// <param name="requestId">The permission's id.</param>
    /// <param name="feedback">What to tell the agent.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>NotFound when no permission with the id is pending.</returns>
    /// <exception cref="InvalidOperationException">The permission declares no Deny choice.</exception>
    public Task<AgentServiceResult<AgentRespondResult>> DenyAsync(
        string requestId,
        string? feedback = null,
        CancellationToken cancellationToken = default)
        => AnswerPendingAsync<PermissionRuntimeRequest>(requestId, request =>
        {
            var choice = request.Request.Choices.FirstOrDefault(static candidate => candidate.Kind == PermissionDecisionKind.Deny)
                ?? throw new InvalidOperationException("No declared Deny choice.");
            return new PermissionResponseEvent(request.Id, request.Request.SourceName, choice.Id, feedback);
        }, cancellationToken);

    /// <summary>Answers a pending question request's first question with text.</summary>
    /// <param name="requestId">The request's id.</param>
    /// <param name="answer">The answer.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>NotFound when no question request with the id is pending.</returns>
    public Task<AgentServiceResult<AgentRespondResult>> AnswerQuestionAsync(
        string requestId,
        string answer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return AnswerPendingAsync<QuestionRuntimeRequest>(requestId, request => new QuestionResponseEvent(
            request.Id,
            request.Request.SourceName,
            QuestionOutcome.Answered,
            [new QuestionAnswer(request.Questions[0].Id, [], answer)]), cancellationToken);
    }

    /// <summary>Answers a pending question request.</summary>
    /// <param name="requestId">The request's id.</param>
    /// <param name="answers">One answer per question.</param>
    /// <param name="outcome">Whether the questions were answered or turned away.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>NotFound when no question request with the id is pending.</returns>
    public Task<AgentServiceResult<AgentRespondResult>> AnswerQuestionsAsync(
        string requestId,
        IReadOnlyList<QuestionAnswer> answers,
        QuestionOutcome outcome = QuestionOutcome.Answered,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(answers);
        return AnswerPendingAsync<QuestionRuntimeRequest>(requestId, request =>
            new QuestionResponseEvent(request.Id, request.Request.SourceName, outcome, [.. answers]), cancellationToken);
    }

    /// <summary>Answers a pending client tool request.</summary>
    /// <param name="requestId">The request's id.</param>
    /// <param name="outcome">How the tool ended.</param>
    /// <param name="content">The tool's output.</param>
    /// <param name="errorMessage">Why it failed or was declined.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>NotFound when no client tool request with the id is pending.</returns>
    public Task<AgentServiceResult<AgentRespondResult>> AnswerClientToolAsync(
        string requestId,
        ClientToolInvokeOutcomeKind outcome,
        IReadOnlyList<IToolResultContent>? content = null,
        string? errorMessage = null,
        CancellationToken cancellationToken = default)
        => AnswerPendingAsync<ClientToolRuntimeRequest>(requestId, request => new ClientToolInvokeOutcomeEvent
        {
            RequestId = request.Id,
            Outcome = outcome,
            Content = content,
            ErrorMessage = errorMessage
        }, cancellationToken);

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
        return Complete(async () =>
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
        => Complete(async () =>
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
    /// The last message the fork keeps; null keeps every message up to the latest one the projection shows.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<AgentServiceResult<ThreadForkResultDto>> ForkAsync(
        string? atMessageId = null,
        CancellationToken cancellationToken = default)
        => Complete(async () =>
        {
            var current = _thread.Target;
            if (current.Key is not { } key)
                return AgentServiceResult<ThreadForkResultDto>.Validation("NoThread", "The thread has not started.");
            atMessageId ??= await _thread.RunOnDispatcherAsync(LatestMessageId).ConfigureAwait(false);
            var forked = await _thread.Services.Threads.ForkThreadAsync(
                    key.SessionId,
                    key.ThreadId,
                    new ForkThreadRequest(
                        NewThreadId: null,
                        FromMessageId: atMessageId,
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

    /// <summary>Sets a session's title.</summary>
    /// <param name="title">The title.</param>
    /// <param name="sessionId">The session; null for this thread's.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The updated session; null when no session is named, or it no longer exists.</returns>
    public Task<SessionDto?> RenameSessionAsync(
        string title,
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return Complete(async () =>
        {
            if ((sessionId ?? _thread.Target.SessionId) is not { } id)
                return null;
            return await _thread.Services.Sessions.UpdateSessionAsync(
                    id,
                    new UpdateSessionRequest(Title: title),
                    cancellationToken)
                .ConfigureAwait(false);
        });
    }

    /// <summary>Shows another thread. Observation restarts and the projection starts again from its history.</summary>
    /// <param name="target">The thread to show.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<AgentServiceResult> NavigateAsync(ThreadTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Complete(() => _thread.SwitchAsync(target, cancellationToken));
    }

    private Task<AgentServiceResult<AgentRespondResult>> AnswerPendingAsync<TRequest>(
        string requestId,
        Func<TRequest, IAgentResponseEvent> answer,
        CancellationToken cancellationToken)
        where TRequest : RuntimeRequest
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        return Complete(async () =>
        {
            var pending = await _thread.RunOnDispatcherAsync(() =>
                _thread.Projection.PendingRequests.OfType<TRequest>().FirstOrDefault(request => request.Id == requestId)).ConfigureAwait(false);
            if (pending is null)
            {
                return AgentServiceResult<AgentRespondResult>.Success(new AgentRespondResult(
                    AgentRespondStatus.NotFound, requestId, "The request is not pending in this thread."));
            }
            var target = pending.Thread ?? _thread.Key;
            if (target is not { } thread)
                return AgentServiceResult<AgentRespondResult>.Validation("NoThread", "The thread has not started.");
            var response = answer(pending);
            return await Guard(() => _thread.Services.MiddlewareResponses.AnswerRequestAsync(
                    thread.SessionId, thread.ThreadId, response, cancellationToken))
                .ConfigureAwait(false);
        });
    }

    private string? LatestMessageId()
    {
        var timeline = _thread.Projection.Timeline;
        for (var index = timeline.Count - 1; index >= 0; index--)
        {
            switch (timeline[index])
            {
                case ThreadMessageItem { Message: { Placement: not MessagePlacement.Optimistic } message }:
                    return message.Id;
                case ThreadWorkItem work:
                    for (var part = work.Work.Parts.Count - 1; part >= 0; part--)
                    {
                        if (work.Work.Parts[part] is ThreadAssistantDraftPart draft)
                            return draft.Message.Id;
                    }
                    break;
            }
        }
        return null;
    }

    private async Task<AgentServiceResult<InputSubmissionDto>> SubmitMessageAsync(
        AIContent[] contents,
        AdditionalPropertiesDictionary? additionalProperties,
        AgentRunConfig? runConfig,
        string clientInputId,
        string? runningAgent,
        CancellationToken cancellationToken)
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
            Messages = [new ChatMessage(ChatRole.User, contents.ToList()) { AdditionalProperties = additionalProperties }],
            // While an execution runs, the message joins it, so it goes to the agent running it.
            AgentId = runningAgent ?? _thread.Target.AgentId,
            RunConfig = layered,
            ClientInputId = clientInputId
        }, cancellationToken).ConfigureAwait(false);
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

    // Service calls do in-process work before their first await, so they run off the dispatcher; the result
    // completes on it.
    private Task<T> Complete<T>(Func<Task<T>> call) => _thread.CompleteOnDispatcherAsync(Task.Run(call));
}
