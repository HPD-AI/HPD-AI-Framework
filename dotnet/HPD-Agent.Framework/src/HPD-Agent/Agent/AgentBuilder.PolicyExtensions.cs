using Microsoft.Extensions.AI;

namespace HPD.Agent;

public partial class AgentBuilder
{
    /// <summary>
    /// Sets the strategy that chooses the delay before retrying a failed function call.
    /// </summary>
    /// <remarks>
    /// The strategy is a process-local part of the definition (<see cref="ResilienceConfig.FunctionRetryStrategy"/>).
    /// It applies when retry is enabled (<see cref="ResilienceConfig.Retry"/>); returning <see langword="null"/>
    /// defers to provider-aware handling.
    /// </remarks>
    public AgentBuilder WithFunctionRetryStrategy(
        Func<Exception, int, CancellationToken, Task<TimeSpan?>> strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        (_config.Resilience ??= new ResilienceConfig()).FunctionRetryStrategy = strategy;
        return this;
    }

    /// <summary>
    /// Sets the strategy that chooses the delay before retrying a failed model call.
    /// </summary>
    /// <remarks>
    /// The strategy is a process-local part of the definition (<see cref="ResilienceConfig.ModelRetryStrategy"/>).
    /// It applies when retry is enabled (<see cref="ResilienceConfig.Retry"/>); returning <see langword="null"/>
    /// defers to provider-aware handling.
    /// </remarks>
    public AgentBuilder WithModelRetryStrategy(
        Func<Exception, int, CancellationToken, Task<TimeSpan?>> strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        (_config.Resilience ??= new ResilienceConfig()).ModelRetryStrategy = strategy;
        return this;
    }

    /// <summary>
    /// Sets the detector that decides whether a function result counts toward the total-error threshold.
    /// </summary>
    /// <remarks>
    /// The detector is a process-local part of the definition (<see cref="ResilienceConfig.ErrorDetector"/>).
    /// It applies when the total-error threshold is enabled (<see cref="ResilienceConfig.TotalErrors"/>).
    /// </remarks>
    public AgentBuilder WithErrorDetector(Func<FunctionResultContent, bool> detector)
    {
        ArgumentNullException.ThrowIfNull(detector);
        (_config.Resilience ??= new ResilienceConfig()).ErrorDetector = detector;
        return this;
    }

    /// <summary>
    /// Sets a PII detector run in addition to the built-in and declarative detectors.
    /// </summary>
    /// <remarks>
    /// The detector is a process-local part of the definition (<see cref="PrivacyConfig.ExternalPIIDetector"/>).
    /// It applies when PII protection is enabled (<see cref="PrivacyConfig.PII"/>).
    /// </remarks>
    public AgentBuilder WithExternalPIIDetector(
        Func<string, CancellationToken, Task<IEnumerable<PIIMatch>>> detector)
    {
        ArgumentNullException.ThrowIfNull(detector);
        (_config.Privacy ??= new PrivacyConfig()).ExternalPIIDetector = detector;
        return this;
    }
}
