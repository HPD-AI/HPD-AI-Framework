using System.Collections.Immutable;

namespace HPD.Agent;

/// <summary>Portable retry, loop protection, and function timeout policy.</summary>
public sealed record ResilienceConfig
{
    /// <summary>Requests provider-aware retry handling. Null disables retry middleware.</summary>
    public RetryPolicySection? Retry { get; init; }

    /// <summary>Requests repeated-call circuit-breaker protection.</summary>
    public CircuitBreakerPolicy? CircuitBreaker { get; init; }

    /// <summary>Requests consecutive-error tracking.</summary>
    public ConsecutiveErrorPolicy? ConsecutiveErrors { get; init; }

    /// <summary>Requests total-error tracking.</summary>
    public TotalErrorPolicy? TotalErrors { get; init; }

    /// <summary>Requests a per-function execution timeout.</summary>
    public TimeSpan? FunctionTimeout { get; init; }

    /// <summary>
    /// Resumption of model responses a provider leaves incomplete. Null uses the defaults: enabled, ten hops.
    /// </summary>
    public ModelContinuationPolicy? ModelContinuation { get; init; }

    /// <summary>
    /// Gets or sets the code-supplied strategy that chooses the delay before retrying a failed function call.
    /// Returning <see langword="null"/> defers to provider-aware handling. Used when <see cref="Retry"/> is set.
    /// </summary>
    [ProcessLocal]
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<Exception, int, CancellationToken, Task<TimeSpan?>>? FunctionRetryStrategy { get; init; }

    /// <summary>
    /// Gets or sets the code-supplied strategy that chooses the delay before retrying a failed model call.
    /// Returning <see langword="null"/> defers to provider-aware handling. Used when <see cref="Retry"/> is set.
    /// </summary>
    [ProcessLocal]
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<Exception, int, CancellationToken, Task<TimeSpan?>>? ModelRetryStrategy { get; init; }
}

/// <summary>
/// Resumes a model response the provider ended before it was finished: the stream ends while its last update still
/// carries a <c>ContinuationToken</c>. Each resumption is another accounted provider attempt.
/// </summary>
public sealed record ModelContinuationPolicy
{
    /// <summary>Default number of follow-up requests per model call.</summary>
    public const int DefaultMaxHops = 10;

    /// <summary>
    /// The <c>AdditionalProperties</c> key under which a call that stopped at <see cref="MaxHops"/> reports the
    /// pending continuation token, base64-encoded from <c>ResponseContinuationToken.ToBytes()</c>.
    /// </summary>
    public const string TokenPropertyKey = "hpd.continuation_token";

    /// <summary>Whether incomplete responses are resumed. When false the incomplete response is returned as it is.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// The most follow-up requests one model call may make. When reached, the call ends with
    /// <c>ChatFinishReason.Length</c> and the token in <c>AdditionalProperties["hpd.continuation_token"]</c>.
    /// </summary>
    public int MaxHops { get; init; } = DefaultMaxHops;
}

/// <summary>Portable retry scopes.</summary>
public sealed record RetryPolicySection
{
    /// <summary>Gets or sets model-call retry behavior.</summary>
    public ModelRetryConfig ModelRetries { get; init; } = new();

    /// <summary>Gets or sets function-call retry behavior.</summary>
    public FunctionRetryConfig FunctionRetries { get; init; } = new();
}

/// <summary>Portable repeated-call circuit-breaker policy.</summary>
public sealed record CircuitBreakerPolicy
{
    public int MaxConsecutiveCalls { get; init; } = 3;

    public string TerminationMessageTemplate { get; init; } =
        "Circuit breaker triggered: Function '{toolName}' with same arguments would be called {count} times consecutively. " +
        "Stopping to prevent infinite loop.";
}

/// <summary>Portable consecutive-error policy.</summary>
public sealed record ConsecutiveErrorPolicy
{
    public int MaxConsecutiveErrors { get; init; } = 3;

    public string TerminationMessageTemplate { get; init; } =
        "Maximum consecutive errors ({count}/{max}) exceeded. " +
        "Stopping execution to prevent infinite error loop.";
}

/// <summary>Portable total-error policy.</summary>
public sealed record TotalErrorPolicy
{
    public int MaxTotalErrors { get; init; } = 10;

    public string TerminationMessageTemplate { get; init; } =
        "Total error threshold ({totalErrors}/{maxErrors}) exceeded. " +
        "Encountered too many errors of varying types. Stopping execution.";
}

/// <summary>Portable privacy policy.</summary>
public sealed record PrivacyConfig
{
    /// <summary>Requests built-in and declarative-regex PII protection.</summary>
    public PIIProtectionPolicy? PII { get; init; }

    /// <summary>
    /// Gets or sets a code-supplied PII detector run in addition to the built-in and declarative detectors.
    /// Used when <see cref="PII"/> is set.
    /// </summary>
    [ProcessLocal]
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<string, CancellationToken, Task<IEnumerable<PIIMatch>>>? ExternalPIIDetector { get; init; }
}

/// <summary>Portable built-in PII detection policy.</summary>
public sealed record PIIProtectionPolicy
{
    public PIIStrategy EmailStrategy { get; init; } = PIIStrategy.Redact;
    public PIIStrategy CreditCardStrategy { get; init; } = PIIStrategy.Block;
    public PIIStrategy SSNStrategy { get; init; } = PIIStrategy.Block;
    public PIIStrategy PhoneStrategy { get; init; } = PIIStrategy.Mask;
    public PIIStrategy IPAddressStrategy { get; init; } = PIIStrategy.Hash;
    public bool ApplyToInput { get; init; } = true;
    public bool ApplyToOutput { get; init; }
    public bool ApplyToToolResults { get; init; }
    public ImmutableArray<DeclarativePIIDetector> CustomDetectors { get; init; } = [];
}

/// <summary>Portable bounded regular-expression PII detector.</summary>
public sealed record DeclarativePIIDetector
{
    public string Name { get; init; } = string.Empty;
    public string Pattern { get; init; } = string.Empty;
    public PIIStrategy Strategy { get; init; } = PIIStrategy.Redact;
    public string? Replacement { get; init; }
}
