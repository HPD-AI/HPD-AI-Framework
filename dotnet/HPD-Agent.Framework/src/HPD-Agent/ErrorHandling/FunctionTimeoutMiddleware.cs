namespace HPD.Agent.Middleware.Function;

/// <summary>
/// Middleware that enforces a timeout for function execution.
/// If a function takes longer than the configured timeout, it will be cancelled.
/// </summary>
/// <remarks>
/// <para><b>Timeout Enforcement:</b></para>
/// <para>
/// Creates a linked cancellation token source with the specified timeout.
/// If the function doesn't complete within the timeout period, the operation
/// is cancelled and a <see cref="FunctionTimeoutException"/> carrying the body task is thrown.
/// </para>
///
/// <para><b>Usage:</b></para>
/// <para>
/// This middleware should be registered INSIDE RetryMiddleware  (so retries happen before timeout),
/// but OUTSIDE permissions middleware (so timeout wraps actual execution).
/// </para>
///
/// <para><b>Example Registration Order:</b></para>
/// <code>
/// .WithRetry()           // Outermost - retry the entire timeout operation
/// .WithFunctionTimeout() // Middle - timeout individual attempts
/// .WithPermissions()     // Innermost - check permissions before execution
/// </code>
/// </remarks>
public class FunctionTimeoutMiddleware : IAgentMiddleware
{
    /// <summary>
    /// The function metadata key (<c>AIFunction.AdditionalProperties</c>) of a function that sets its own deadline and so is not
    /// subject to this timeout: the value is <see langword="true"/>. The calls such a function makes keep the timeout.
    /// </summary>
    internal const string ExemptKey = "HPD.FunctionTimeoutExempt";

    private readonly TimeSpan _timeout;

    /// <summary>
    /// Creates a new function timeout middleware with the specified timeout.
    /// </summary>
    /// <param name="timeout">Maximum time allowed for function execution</param>
    public FunctionTimeoutMiddleware(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentException("Timeout must be greater than zero", nameof(timeout));

        _timeout = timeout;
    }

    /// <summary>
    /// Wraps function execution with timeout enforcement.
    /// </summary>
    public async Task<object?> WrapFunctionCallAsync(
        FunctionRequest request,
        Func<FunctionRequest, Task<object?>> handler,
        CancellationToken cancellationToken)
    {
        if (request.Function?.AdditionalProperties.TryGetValue(ExemptKey, out var exempt) == true && exempt is true)
            return await handler(request).ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var task = handler(request with { CancellationToken = deadline.Token });
        try
        {
            return await task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            // Observe a later failure from a non-cooperative handler without leaving the waiter alive.
            _ = task.ContinueWith(static completed => _ = completed.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw new FunctionTimeoutException(request.Function?.Name ?? "Unknown", _timeout, task);
        }
    }
}

/// <summary>
/// Thrown when <see cref="FunctionTimeoutMiddleware"/> stops waiting for a function body. The wait ended; the body
/// may still be running. <see cref="BodyTask"/> tells whether it has finished since.
/// </summary>
public sealed class FunctionTimeoutException : TimeoutException
{
    /// <summary>Creates the exception for a body that did not finish within <paramref name="timeout"/>.</summary>
    public FunctionTimeoutException(string functionName, TimeSpan timeout, Task bodyTask)
        : base($"Function '{functionName}' timed out after {timeout.TotalSeconds:F1} seconds")
    {
        FunctionName = functionName ?? throw new ArgumentNullException(nameof(functionName));
        Timeout = timeout;
        BodyTask = bodyTask ?? throw new ArgumentNullException(nameof(bodyTask));
    }

    /// <summary>The function whose wait timed out.</summary>
    public string FunctionName { get; }

    /// <summary>The timeout that elapsed.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>The body task that was being waited for. It may still be running.</summary>
    public Task BodyTask { get; }

    /// <summary>Whether the body is known to have stopped at the time of the call.</summary>
    public FunctionBodySettlement Settlement =>
        BodyTask.IsCompleted ? FunctionBodySettlement.Settled : FunctionBodySettlement.Unsettled;
}
