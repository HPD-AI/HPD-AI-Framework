using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Tracks total errors across iterations (regardless of type) and terminates when threshold is exceeded.
/// Complements ErrorTrackingMiddleware (which only counts consecutive errors of the same pattern).
///
/// This catches scenarios where the agent encounters different errors progressively:
/// - Iteration 1: Timeout error
/// - Iteration 2: Permission denied
/// - Iteration 3: Resource exhausted
/// After N such different errors, this middleware stops execution.
/// </summary>
/// <remarks>
/// <para><b>UNIFIED MIDDLEWARE:</b></para>
/// <para>
/// This middleware implements <see cref="IAgentMiddleware"/> and is stateless -
/// all state flows through the context via <see cref="TotalErrorThresholdStateData"/>.
/// This preserves Agent's thread-safety guarantee for concurrent RunAsync() calls.
/// </para>
///
/// <para><b>Error tracking happens in AfterIterationAsync:</b></para>
/// <list type="number">
/// <item>Counts any errors (regardless of type or consecutiveness)</item>
/// <item>Updates TotalErrorThresholdStateData via context.UpdateState()</item>
/// <item>Checks threshold and triggers termination if exceeded</item>
/// </list>
///
/// <para><b>Relationship to other middlewares:</b></para>
/// <list type="bullet">
/// <item>ErrorTrackingMiddleware: Stops on 3 CONSECUTIVE same errors</item>
/// <item>CircuitBreakerMiddleware: Stops on 3 IDENTICAL tool calls</item>
/// <item>TotalErrorThresholdMiddleware: Stops on N TOTAL errors (any type)</item>
/// </list>
///
/// <para><b>When triggered:</b></para>
/// <list type="number">
/// <item>Emits a <see cref="TotalErrorThresholdExceededEvent"/> for observability</item>
/// <item>Signals termination via Properties["IsTerminated"] = true</item>
/// <item>Provides a termination message with error count</item>
/// </list>
/// </remarks>
/// <example>
/// <code>
/// // The agent's definition implies the middleware.
/// var assistant = new AgentConfig()
///     .WithErrorTracking(maxConsecutiveErrors: 3)        // Consecutive same errors
///     .WithCircuitBreaker(maxConsecutiveCalls: 3)        // Identical tool calls
///     .WithTotalErrorThreshold(maxTotalErrors: 10);      // Any/all errors combined
///
/// // Or with custom configuration
/// var customAssistant = new AgentConfig()
///     .WithTotalErrorThreshold(config =>
///     {
///         config.MaxTotalErrors = 15;
///         config.TerminationMessageTemplate = "Encountered {count} errors total. Stopping.";
///     });
/// </code>
/// </example>
public class TotalErrorThresholdMiddleware : IAgentMiddleware
{
    //      
    // CONFIGURATION (not state - set at registration time)
    //      

    /// <summary>
    /// Maximum total errors allowed before triggering termination.
    /// Default: 10 (allows for some failures but prevents total degradation).
    /// </summary>
    public int MaxTotalErrors { get; set; } = 10;

    /// <summary>
    /// Custom termination message template.
    /// Placeholders: {totalErrors}, {maxErrors}
    /// </summary>
    public string TerminationMessageTemplate { get; set; } =
        "Total error threshold ({totalErrors}/{maxErrors}) exceeded. " +
        "Encountered too many errors of varying types. Stopping execution.";

    //      
    // HOOKS (stateless - read/write via context)
    //      

    /// <summary>
    /// Called BEFORE the LLM call begins.
    /// Checks if we're already at threshold to prevent wasted LLM calls.
    /// </summary>
    public async Task BeforeIterationAsync(
        BeforeIterationContext context,
        CancellationToken cancellationToken)
    {
        // Skip check on first iteration (no previous errors to check)
        if (context.Iteration == 0)
            return;

        // Check threshold
        var currentErrorCount = context.GetMiddlewareState<TotalErrorThresholdStateData>()?
            .TotalErrorCount ?? 0;

        if (currentErrorCount >= MaxTotalErrors)
        {
            // Already at threshold - terminate before wasting LLM call
            await TriggerTerminationAsync(context, currentErrorCount);
        }

    }

    /// <summary>
    /// Called AFTER tool execution completes.
    /// Counts any errors and updates total error count.
    /// </summary>
    public async Task AfterIterationAsync(
        AfterIterationContext context,
        CancellationToken cancellationToken)
    {
        // Count every call whose disposition is an error (regardless of type or consecutiveness).
        // Result text is never inspected: a successful result that reads "Error: ..." is not an error.
        var errorCount = context.ToolOutcomes.Values.Count(static outcome => outcome.Outcome.IsError);

        if (errorCount > 0)
        {
            // Update state with cumulative error count
            context.UpdateMiddlewareState<TotalErrorThresholdStateData>(s => s with
            {
                TotalErrorCount = s.TotalErrorCount + errorCount
            });

            // Check if this iteration puts us over threshold
            var currentTotalCount = context.GetMiddlewareState<TotalErrorThresholdStateData>()?
                .TotalErrorCount ?? 0;

            if (currentTotalCount >= MaxTotalErrors)
            {
                await TriggerTerminationAsync(context, currentTotalCount);
            }
        }

    }

    //      
    // HELPERS
    //      

    /// <summary>
    /// Triggers termination by setting termination flag and reason in context.
    /// Emits event for observability.
    /// </summary>
    private async Task TriggerTerminationAsync(HookContext context, int totalErrorCount)
    {
        // Format termination message with current counts
        var message = TerminationMessageTemplate
            .Replace("{totalErrors}", totalErrorCount.ToString())
            .Replace("{maxErrors}", MaxTotalErrors.ToString());

        // Signal termination via state update
        context.UpdateState(s => s with
        {
            IsTerminated = true,
            TerminationReason = message
        });

        // Emit event for observability
        // Emit TextDeltaEvent for user visibility (matching original behavior)
        try
        {
            await context.PublishAsync(new TextDeltaEvent(message, Guid.NewGuid().ToString()));
        }
        catch (InvalidOperationException)
        {
            // EventCoordinator not configured - event emission is optional
        }

        // Emit observability event
        try
        {
            await context.PublishAsync(new TotalErrorThresholdExceededEvent(
                AgentName: context.AgentName,
                TotalErrorCount: totalErrorCount,
                MaxTotalErrors: MaxTotalErrors,
                Iteration: 0)); // V2 TODO: Not all contexts have Iteration
        }
        catch (InvalidOperationException)
        {
            // EventCoordinator not configured - event emission is optional
        }
    }
}

/// <summary>
/// Event emitted when total error threshold is exceeded.
/// Used for observability and telemetry.
/// </summary>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("TOTAL_ERROR_THRESHOLD_EXCEEDED")]
public record TotalErrorThresholdExceededEvent(
    string AgentName,
    int TotalErrorCount,
    int MaxTotalErrors,
    int Iteration) : AgentResilienceEvent, IObservabilityEvent, IErrorEvent
{
    /// <inheritdoc />
    [System.Text.Json.Serialization.JsonIgnore]
    public string ErrorMessage => $"Total error threshold ({TotalErrorCount}/{MaxTotalErrors}) exceeded";

    /// <inheritdoc />
    [System.Text.Json.Serialization.JsonIgnore]
    public Exception? Exception => null;
}
