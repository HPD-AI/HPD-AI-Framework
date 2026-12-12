using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;

namespace HPD.Agent.Middleware;

/// <summary>
/// Middleware interface for agent lifecycle hooks (V2).
/// All hooks have default no-op implementations - implement only what you need.
/// </summary>
/// <remarks>
/// <para><b>V2 Improvements:</b></para>
/// <list type="bullet">
/// <item>  Typed contexts - compile-time safety, no NULL properties</item>
/// <item>  Immutable requests - preserve original for debugging/retry</item>
/// <item>  Streaming-first architecture - all LLM calls stream by default</item>
/// <item>  Centralized errors - OnErrorAsync observes terminal operation failures</item>
/// <item>  Immediate state updates - no scheduled updates</item>
/// </list>
///
/// <para><b>Lifecycle Overview:</b></para>
/// <code>
/// BeforeMessageTurnAsync(BeforeMessageTurnContext)
///   └─► [LOOP] BeforeIterationAsync(BeforeIterationContext)
///               └─► WrapModelTurnStreamingAsync(AgentModelTurnRequest) - streaming model turn
///               └─► BeforeToolExecutionAsync(BeforeToolExecutionContext)
///                     └─► [GROUP] BeforeFunctionAsync(BeforeFunctionContext) for every call, serially in group order
///                     └─► [GROUP] WrapFunctionCallAsync(FunctionRequest) per admitted call, under bounded concurrency
///                     └─► [GROUP] AfterFunctionAsync(AfterFunctionContext) per call, serially in group order;
///                         sees Group and InvocationIdentity; may change only its own call; events, payload,
///                         normalization, offloading and the model message are built from the value it leaves
///               └─► AfterIterationAsync(AfterIterationContext)
///   └─► AfterMessageTurnAsync(AfterMessageTurnContext)
///
/// [ON ERROR]: OnErrorAsync(ErrorContext) - reverse order
/// </code>
///
/// <para><b>Execution Order:</b></para>
/// <para>
/// Before* hooks run in registration order.<br/>
/// After* hooks run in reverse registration order (stack unwinding).<br/>
/// Wrap* hooks run in chain order (first registered = outermost wrapper).<br/>
/// OnErrorAsync runs in reverse registration order (error unwinding).
/// </para>
/// </remarks>
public interface IAgentMiddleware
{
    //
    // RUNTIME LEVEL (once per StartAsync/StopAsync runtime instance)
    //

    /// <summary>
    /// Called before the agent runtime input loop starts.
    /// Use for: runtime resource allocation, audio/realtime setup, startup validation.
    /// </summary>
    Task BeforeStartAsync(
        BeforeStartContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>
    /// Called after the agent runtime input loop has started.
    /// Use for: runtime availability diagnostics and background work that depends on the loop.
    /// </summary>
    Task AfterStartedAsync(
        AfterStartedContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>
    /// Called before the agent runtime input loop stops.
    /// Use for: graceful drain choices, buffer flushing, shutdown diagnostics.
    /// </summary>
    Task BeforeStopAsync(
        BeforeStopContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>
    /// Called after the agent runtime input loop has stopped and registered resources were disposed.
    /// Use for: final telemetry and cleanup confirmation.
    /// </summary>
    Task AfterStoppedAsync(
        AfterStoppedContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    //
    // CHANNEL LEVEL (once per channel key)
    //

    /// <summary>
    /// Called once when a channel key's record is created, on its first open, before any input is admitted. Not
    /// called again when the key reopens, resumes or the runtime restarts; with <c>ChannelOptions.Persist</c> false,
    /// closing removes the record, so the next open calls it again.
    /// Use for: onboarding, greetings, loading what the conversation needs.
    /// </summary>
    /// <remarks>
    /// Only the runtime's shared middleware (<c>AgentRuntimeBuilder.WithMiddleware</c>) gets it: no agent has been
    /// chosen yet. Input sent meanwhile waits for it to return, up to
    /// <c>AgentRuntimeBuilder.WithChannelOpenedTimeout</c>, then proceeds while it keeps running, and a warning is
    /// logged. Only input waits: output the adapter writes meanwhile, such as its own <c>SayAsync</c>, can land before
    /// the hook's greeting. An exception goes to <see cref="OnErrorAsync"/> with <see cref="ErrorSource.Channel"/> and
    /// the channel proceeds.
    /// </remarks>
    Task OnChannelOpenedAsync(
        ChannelOpenedContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    //
    // INPUT LEVEL (once per AgentInputEvent)
    //

    /// <summary>
    /// Called before a runtime input event is dispatched to its input handler.
    /// Use for input-level policy, normalization, auditing, and metrics that apply
    /// to user messages and runtime control inputs alike.
    /// </summary>
    Task BeforeInputAsync(
        BeforeInputContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>
    /// Called after a runtime input event handler completes, fails, or is cancelled.
    /// Use for input-level metrics, cleanup, and diagnostics. This hook runs for
    /// inputs that never become message turns.
    /// </summary>
    Task AfterInputAsync(
        AfterInputContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    //
    // TURN LEVEL (once per user message)
    //

    /// <summary>
    /// Called BEFORE processing a user message turn.
    /// Use for: RAG injection, memory retrieval, context augmentation.
    /// </summary>
    /// <param name="context">Typed context with UserMessage, ThreadHistory</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task BeforeMessageTurnAsync(
        BeforeMessageTurnContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>
    /// Called after the final response exists but before turn history and accounting are sealed.
    /// Provider work and supported durable turn-history mutations must complete in this hook.
    /// </summary>
    /// <param name="context">Typed context with FinalResponse, TurnHistory</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task AfterMessageTurnAsync(
        AfterMessageTurnContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    //
    // ITERATION LEVEL (once per LLM call)
    //

    /// <summary>
    /// Called BEFORE each LLM iteration.
    /// Use for: Prompt modification, message injection, option tuning.
    /// </summary>
    /// <param name="context">Typed context with Iteration, Messages, Options</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task BeforeIterationAsync(
        BeforeIterationContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>
    /// Wraps the model turn with full streaming control.
    /// Use for: retry, caching, request modification, streaming transformation, progressive metrics.
    /// </summary>
    /// <remarks>
    /// <para><b>Streaming Architecture:</b></para>
    /// <para>
    /// The agent ALWAYS uses streaming for LLM calls. This hook gives middleware full control
    /// over the streaming response updates, or can simply pass through if no interception is needed.
    /// </para>
    ///
    /// <para><b>Null Semantics - Opt-in Pattern:</b></para>
    /// <para>
    /// Return <c>null</c> (default) to indicate "I don't need to intercept streaming."
    /// The pipeline will pass through the stream directly without invoking your middleware.
    /// Only override this method if your middleware specifically needs streaming access.
    /// </para>
    ///
    /// <para><b>Use Cases:</b></para>
    /// <list type="bullet">
    /// <item><b>Token-level inspection:</b> Progressive token counting, metrics collection</item>
    /// <item><b>Streaming transformation:</b> Modify or filter updates mid-stream</item>
    /// <item><b>Progressive synthesis:</b> TTS Quick Answer (speak first sentence while LLM continues)</item>
    /// <item><b>Retry/Caching:</b> Buffer stream for retry logic or cache storage</item>
    /// <item><b>Request modification:</b> Modify request before calling handler</item>
    /// </list>
    ///
    /// <para><b>Example: Progressive Token Counting</b></para>
    /// <code>
    /// public IAsyncEnumerable&lt;AgentModelUpdate&gt;? WrapModelTurnStreamingAsync(
    ///     AgentModelTurnRequest request,
    ///     Func&lt;AgentModelTurnRequest, IAsyncEnumerable&lt;AgentModelUpdate&gt;&gt; handler,
    ///     [EnumeratorCancellation] CancellationToken ct)
    /// {
    ///     return CountTokensAsync(request, handler, ct);
    /// }
    ///
    /// private async IAsyncEnumerable&lt;AgentModelUpdate&gt; CountTokensAsync(
    ///     AgentModelTurnRequest request,
    ///     Func&lt;AgentModelTurnRequest, IAsyncEnumerable&lt;AgentModelUpdate&gt;&gt; handler,
    ///     [EnumeratorCancellation] CancellationToken ct)
    /// {
    ///     int tokenCount = 0;
    ///
    ///     await foreach (var update in handler(request).WithCancellation(ct))
    ///     {
    ///         // Count tokens as they stream
    ///         if (update.Contents != null)
    ///         {
    ///             foreach (var content in update.Contents)
    ///                 if (content is TextContent text)
    ///                     tokenCount += EstimateTokens(text.Text);
    ///         }
    ///
    ///         yield return update;
    ///     }
    ///
    ///     // Emit final count after stream completes
    ///     await context.PublishAsync(new TokenUsageEvent(tokenCount), ct);
    /// }
    /// </code>
    ///
    /// <para><b>Example: Simple Retry (buffered)</b></para>
    /// <code>
    /// public IAsyncEnumerable&lt;AgentModelUpdate&gt;? WrapModelTurnStreamingAsync(
    ///     AgentModelTurnRequest request,
    ///     Func&lt;AgentModelTurnRequest, IAsyncEnumerable&lt;AgentModelUpdate&gt;&gt; handler,
    ///     [EnumeratorCancellation] CancellationToken ct)
    /// {
    ///     return RetryAsync(request, handler, ct);
    /// }
    ///
    /// private async IAsyncEnumerable&lt;AgentModelUpdate&gt; RetryAsync(
    ///     AgentModelTurnRequest request,
    ///     Func&lt;AgentModelTurnRequest, IAsyncEnumerable&lt;AgentModelUpdate&gt;&gt; handler,
    ///     [EnumeratorCancellation] CancellationToken ct)
    /// {
    ///     for (int attempt = 0; attempt &lt; 3; attempt++)
    ///     {
    ///         var updates = new List&lt;AgentModelUpdate&gt;();
    ///         try
    ///         {
    ///             await foreach (var update in handler(request).WithCancellation(ct))
    ///             {
    ///                 updates.Add(update);
    ///             }
    ///
    ///             // Success - replay buffered updates
    ///             foreach (var update in updates)
    ///                 yield return update;
    ///             yield break;
    ///         }
    ///         catch (Exception ex) when (ShouldRetry(ex) &amp;&amp; attempt &lt; 2)
    ///         {
    ///             await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
    ///         }
    ///     }
    /// }
    /// </code>
    /// </remarks>
    /// <param name="request">Immutable request object</param>
    /// <param name="handler">Next handler in chain - call this to continue the pipeline</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Null (default) to pass through without interception, or async enumerable to intercept streaming</returns>
    IAsyncEnumerable<AgentModelUpdate>? WrapModelTurnStreamingAsync(
        AgentModelTurnRequest request,
        Func<AgentModelTurnRequest, IAsyncEnumerable<AgentModelUpdate>> handler,
        CancellationToken cancellationToken)
        => null;  // null = "I don't need to intercept streaming"

    /// <summary>
    /// Called AFTER LLM returns but BEFORE tools execute.
    /// Use for: Tool validation, permission checks, tool filtering.
    /// </summary>
    /// <param name="context">Typed context with Response, ToolCalls</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task BeforeToolExecutionAsync(
        BeforeToolExecutionContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>
    /// Called AFTER all tools complete for this iteration.
    /// Use for: Result aggregation, error recovery, telemetry.
    /// </summary>
    /// <param name="context">Typed context with ToolResults</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task AfterIterationAsync(
        AfterIterationContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    //
    // FUNCTION LEVEL (once per tool call)
    //

    /// <summary>
    /// Called BEFORE each individual function executes (admission).
    /// Use for: Argument validation, permission checks, logging.
    /// </summary>
    /// <remarks>
    /// Every call is admitted through this one hook, including a single call (a group of one).
    /// Admission runs serially in group order, and every admission in a group finishes before any
    /// function body in that group starts. If admission ends the execution, no body in the group starts and
    /// the remaining calls are reported as not run.
    /// A middleware that acts on the whole set (one combined approval, a quota, conflict detection) reads
    /// <see cref="BeforeFunctionContext.Group"/>, decides when it admits the group's first call
    /// (<see cref="InvocationGroupView.IsFirst"/>), and records the decision in middleware state; later calls
    /// in the group read it.
    /// </remarks>
    /// <param name="context">Typed context with Function, CallId, Arguments</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task BeforeFunctionAsync(
        BeforeFunctionContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>
    /// Wraps function execution with full control.
    /// Use for: retry, caching, timeout, result transformation.
    /// </summary>
    /// <remarks>
    /// <para><b>Example: Function Retry</b></para>
    /// <code>
    /// public async Task&lt;object?&gt; WrapFunctionCallAsync(
    ///     FunctionRequest request,
    ///     Func&lt;FunctionRequest, Task&lt;object?&gt;&gt; handler,
    ///     CancellationToken ct)
    /// {
    ///     for (int attempt = 0; attempt &lt; 3; attempt++)
    ///     {
    ///         try { return await handler(request); }
    ///         catch (Exception ex) when (ShouldRetry(ex) &amp;&amp; attempt &lt; 2)
    ///         {
    ///             await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
    ///         }
    ///     }
    ///     return await handler(request);
    /// }
    /// </code>
    /// </remarks>
    /// <param name="request">Immutable request object</param>
    /// <param name="handler">Next handler in chain</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task<object?> WrapFunctionCallAsync(
        FunctionRequest request,
        Func<FunctionRequest, Task<object?>> handler,
        CancellationToken cancellationToken)
        => handler(request);

    /// <summary>
    /// Called AFTER a function completes, serially in group order inside the completion lane.
    /// Use for: Result transformation and redaction, disposition changes, error handling, telemetry.
    /// </summary>
    /// <remarks>
    /// This hook is the policy point for a call's value: normalization, offloading, tool events, the observable
    /// payload and the model message are all built from <see cref="AfterFunctionContext.Result"/> as the last hook left
    /// it, never from the raw body result (<see cref="AfterFunctionContext.OriginalResult"/>). The context carries
    /// <see cref="AfterFunctionContext.Group"/> and <see cref="AfterFunctionContext.InvocationIdentity"/>. A hook changes only
    /// its own call: the value and the disposition (<see cref="AfterFunctionContext.SetOutcome"/>). To end the execution,
    /// a hook updates the loop state (<c>context.UpdateState(s =&gt; s with { IsTerminated = true })</c>); the result is
    /// committed first. An exception from a hook is published as a <see cref="MiddlewareErrorEvent"/> and execution continues.
    /// </remarks>
    /// <param name="context">Typed context with Function, Result, Exception</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task AfterFunctionAsync(
        AfterFunctionContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    //
    // THREAD LIFECYCLE
    //

    /// <summary>
    /// Called after a target thread has been materialized in memory for a fork,
    /// but before that target thread is persisted.
    /// Use for: compacting copied history, stamping thread-local metadata, or
    /// rewriting target thread middleware state before the thread becomes durable.
    /// </summary>
    /// <param name="context">Typed context with source thread, target thread, fork index, and fork message id.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task BeforeThreadForkCommitAsync(
        BeforeThreadForkCommitContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    //
    // ERROR HANDLING (NEW IN V2)
    //

    /// <summary>
    /// Called once when a model, function, iteration, message-turn, input, runtime,
    /// channel, or thread-fork operation fails.
    /// </summary>
    /// <remarks>
    /// <para><b>Execution Order:</b></para>
    /// <para>
    /// OnErrorAsync executes in reverse registration order for each terminal failure.
    /// Caller cancellation is reported through the cancellation lifecycle instead of
    /// OnErrorAsync.
    /// </para>
    /// <para>
    /// Registration: [ErrorLogger, CircuitBreaker, Telemetry]<br/>
    /// Execution: Telemetry.OnErrorAsync → CircuitBreaker.OnErrorAsync → ErrorLogger.OnErrorAsync
    /// </para>
    ///
    /// <para><b>Error Propagation:</b></para>
    /// <list type="bullet">
    /// <item>OnErrorAsync is an observation hook; the original failure continues to propagate after handlers complete</item>
    /// <item>An exception from an OnErrorAsync handler is ignored so it cannot replace the original failure</item>
    /// <item>To stop further iterations after observing an error, use <c>context.UpdateState(s => s with { IsTerminated = true })</c></item>
    /// <item>If OnErrorAsync itself throws, the original error is preserved and propagated</item>
    /// <item>Error handlers execute in sequence - each handler sees the original error</item>
    /// </list>
    ///
    /// <para><b>Use Cases:</b></para>
    /// <list type="bullet">
    /// <item>Centralized error logging</item>
    /// <item>Circuit breaker logic (count errors, terminate on threshold)</item>
    /// <item>Error transformation (e.g., sanitize error messages)</item>
    /// <item>Graceful degradation (swallow errors for non-critical operations)</item>
    /// </list>
    ///
    /// <para><b>Example: Circuit Breaker with Graceful Termination</b></para>
    /// <code>
    /// public Task OnErrorAsync(ErrorContext context, CancellationToken ct)
    /// {
    ///     if (context.Source == ErrorSource.ToolCall)
    ///     {
    ///         var errorState = context.State.MiddlewareState.ErrorTracking ?? new();
    ///         var newState = errorState.IncrementFailures();
    ///
    ///         if (newState.ConsecutiveFailures >= 3)
    ///         {
    ///             // Swallow error and gracefully terminate
    ///             context.UpdateState(s => s with
    ///             {
    ///                 IsTerminated = true,
    ///                 TerminationReason = "Circuit breaker: too many errors"
    ///             });
    ///         }
    ///         else
    ///         {
    ///             // Update error count but let error propagate
    ///             context.UpdateState(s => s with
    ///             {
    ///                 MiddlewareState = s.MiddlewareState.WithErrorTracking(newState)
    ///             });
    ///         }
    ///     }
    ///
    ///     return Task.CompletedTask;
    /// }
    /// </code>
    /// </remarks>
    /// <param name="context">Error context with error details and source</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task OnErrorAsync(
        ErrorContext context,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
}
