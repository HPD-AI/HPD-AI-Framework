using System.Collections.Immutable;
using HPD.Agent.Middleware;
using HPD.Agent.Middleware.Function;

namespace HPD.Agent;

/// <summary>
/// Methods that write an agent definition's middleware references and the policies its built-in middleware is
/// derived from: resilience, error handling, PII protection, and harness collapsing.
/// </summary>
/// <remarks>
/// Each policy method writes the definition only. When the runtime builds an agent it derives that agent's
/// middleware from its own definition, so a policy set on one agent never runs for another.
/// </remarks>
public static class AgentConfigMiddlewareExtensions
{
    /// <summary>Adds a configurable middleware, constructed by the framework with <paramref name="config"/>.</summary>
    /// <typeparam name="T">The middleware type. It takes <c>IConfig&lt;T&gt;</c> and has a generated registration.</typeparam>
    /// <param name="agentConfig">The definition.</param>
    /// <param name="config">The middleware's configuration object.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The middleware's identity and its configuration, encoded through its generated contract, are appended to
    /// <see cref="AgentConfig.Middlewares"/>, so every agent built from the definition constructs its own instance.
    /// </remarks>
    public static AgentConfig WithMiddleware<T>(this AgentConfig agentConfig, object config) where T : IAgentMiddleware
    {
        ArgumentNullException.ThrowIfNull(agentConfig);
        ArgumentNullException.ThrowIfNull(config);
        var type = typeof(T);
        var path = $"builder.middlewares[{type.Name}]";
        var factory = GeneratedAgentCatalog.FindMiddleware(type);
        if (factory?.Config is not { } definition)
            throw new AgentRunConfigurationException("middleware_config_not_supported", path,
                $"Middleware '{type}' does not take IConfig<T>, or has no generated registration.");
        if (agentConfig.Middlewares.Any(reference => string.Equals(reference.Name, factory.Name, StringComparison.Ordinal)))
            throw new InvalidOperationException($"Middleware '{type}' configuration has already been supplied.");
        definition.Contract.Validate(config);
        agentConfig = agentConfig with { Middlewares = agentConfig.Middlewares.Add(new MiddlewareReference
        {
            Name = factory.Name,
            Config = definition.Contract.Encode(config).Clone()
        }) };
        return agentConfig;
    }

    /// <summary>Enables the circuit breaker, which stops the run when the same tool is called with identical arguments repeatedly.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="maxConsecutiveCalls">Maximum consecutive identical calls before triggering (default: 3).</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithCircuitBreaker(this AgentConfig config, int maxConsecutiveCalls = 3)
    {
        ArgumentNullException.ThrowIfNull(config);
        var middleware = new CircuitBreakerMiddleware
        {
            MaxConsecutiveCalls = maxConsecutiveCalls
        };
        config = config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { CircuitBreaker = CircuitBreakerPolicyFrom(middleware) } };
        return config;
    }

    /// <summary>Enables the circuit breaker with custom settings.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Sets the circuit breaker's options.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithCircuitBreaker(this AgentConfig config, Action<CircuitBreakerMiddleware> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        var middleware = new CircuitBreakerMiddleware();
        configure(middleware);
        config = config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { CircuitBreaker = CircuitBreakerPolicyFrom(middleware) } };
        return config;
    }

    /// <summary>Enables consecutive-error tracking, which stops the run after repeated failed iterations.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="maxConsecutiveErrors">Maximum consecutive errors before terminating (default: 3).</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithErrorTracking(this AgentConfig config, int maxConsecutiveErrors = 3)
    {
        ArgumentNullException.ThrowIfNull(config);
        var middleware = new ErrorTrackingMiddleware
        {
            MaxConsecutiveErrors = maxConsecutiveErrors
        };
        config = config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { ConsecutiveErrors = ConsecutiveErrorPolicyFrom(middleware) } };
        return config;
    }

    /// <summary>Enables consecutive-error tracking with custom settings.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Sets the error tracker's options.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithErrorTracking(this AgentConfig config, Action<ErrorTrackingMiddleware> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        var middleware = new ErrorTrackingMiddleware();
        configure(middleware);
        config = config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { ConsecutiveErrors = ConsecutiveErrorPolicyFrom(middleware) } };
        return config;
    }

    /// <summary>Enables the total-error threshold, which stops the run after too many errors in total.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="maxTotalErrors">Maximum total errors before terminating (default: 10).</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithTotalErrorThreshold(this AgentConfig config, int maxTotalErrors = 10)
    {
        ArgumentNullException.ThrowIfNull(config);
        var middleware = new TotalErrorThresholdMiddleware
        {
            MaxTotalErrors = maxTotalErrors
        };
        config = config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { TotalErrors = TotalErrorPolicyFrom(middleware) } };
        return config;
    }

    /// <summary>Enables the total-error threshold with custom settings.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Sets the threshold's options.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithTotalErrorThreshold(this AgentConfig config, Action<TotalErrorThresholdMiddleware> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        var middleware = new TotalErrorThresholdMiddleware();
        configure(middleware);
        return config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { TotalErrors = TotalErrorPolicyFrom(middleware) } };
    }

    /// <summary>Enables function retry with the default policy, keeping a policy set earlier.</summary>
    /// <param name="config">The definition.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithRetry(this AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { Retry = (config.Resilience ?? new ResilienceConfig()).Retry ?? new RetryPolicySection() } };
        return config;
    }

    /// <summary>Enables function retry and updates its policy.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Updates the retry policy.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithRetry(this AgentConfig config, Func<RetryPolicySection, RetryPolicySection> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        var resilience = config.Resilience ?? new ResilienceConfig();
        var retry = configure(resilience.Retry ?? new RetryPolicySection()) ?? throw new InvalidOperationException(
            "The WithRetry callback returned null. Return the settings to use, such as r => r with { ... }.");
        return config with { Resilience = resilience with { Retry = retry } };
    }

    /// <summary>Enables the function timeout, keeping a timeout set earlier (default: 30 seconds).</summary>
    /// <param name="config">The definition.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithFunctionTimeout(this AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.WithFunctionTimeout(config.Resilience?.FunctionTimeout ?? TimeSpan.FromSeconds(30));
    }

    /// <summary>Sets the function timeout.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="timeout">The maximum duration of one function call.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithFunctionTimeout(this AgentConfig config, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { FunctionTimeout = timeout } };
        return config;
    }

    /// <summary>Configures error formatting with its secure defaults, keeping settings made earlier.</summary>
    /// <param name="config">The definition.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithErrorFormatting(this AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { ErrorHandling = config.ErrorHandling ?? new ErrorHandlingConfig() };
        return config;
    }

    /// <summary>Configures whether detailed error messages are included in the chat.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="includeDetailedErrors">Whether detailed errors reach the model.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithErrorFormatting(this AgentConfig config, bool includeDetailedErrors)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { ErrorHandling = (config.ErrorHandling ?? new ErrorHandlingConfig()) with { IncludeDetailedErrorsInChat = includeDetailedErrors } };
        return config;
    }

    /// <summary>
    /// Enables the complete error-handling stack: circuit breaker, consecutive-error tracking, total-error
    /// threshold, retry, function timeout, and error formatting.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="maxConsecutiveCalls">Circuit breaker limit for identical consecutive calls.</param>
    /// <param name="maxConsecutiveErrors">Maximum consecutive errors.</param>
    /// <param name="maxTotalErrors">Maximum total errors.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithErrorHandling(
        this AgentConfig config,
        int maxConsecutiveCalls = 5,
        int maxConsecutiveErrors = 3,
        int maxTotalErrors = 10)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config
            .WithCircuitBreaker(maxConsecutiveCalls)
            .WithErrorTracking(maxConsecutiveErrors)
            .WithTotalErrorThreshold(maxTotalErrors)
            .WithRetry()
            .WithFunctionTimeout()
            .WithErrorFormatting();
    }

    /// <summary>Enables the complete error-handling stack with custom settings for each part.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configureCircuitBreaker">Sets the circuit breaker's options.</param>
    /// <param name="configureErrorTracking">Sets the error tracker's options.</param>
    /// <param name="configureTotalThreshold">Sets the total-error threshold's options.</param>
    /// <param name="configureRetry">Updates the retry policy.</param>
    /// <param name="configureFunctionTimeout">The function timeout.</param>
    /// <param name="includeDetailedErrorsInChat">Whether detailed errors reach the model.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithErrorHandling(
        this AgentConfig config,
        Action<CircuitBreakerMiddleware> configureCircuitBreaker,
        Action<ErrorTrackingMiddleware>? configureErrorTracking = null,
        Action<TotalErrorThresholdMiddleware>? configureTotalThreshold = null,
        Func<RetryPolicySection, RetryPolicySection>? configureRetry = null,
        TimeSpan? configureFunctionTimeout = null,
        bool? includeDetailedErrorsInChat = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (configureCircuitBreaker != null)
            config = config.WithCircuitBreaker(configureCircuitBreaker);
        else
            config = config.WithCircuitBreaker(maxConsecutiveCalls: 5);

        if (configureErrorTracking != null)
            config = config.WithErrorTracking(configureErrorTracking);
        else
            config = config.WithErrorTracking(maxConsecutiveErrors: 3);

        if (configureTotalThreshold != null)
            config = config.WithTotalErrorThreshold(configureTotalThreshold);
        else
            config = config.WithTotalErrorThreshold(maxTotalErrors: 10);

        if (configureRetry != null)
            config = config.WithRetry(configureRetry);
        else
            config = config.WithRetry();

        if (configureFunctionTimeout.HasValue)
            config = config.WithFunctionTimeout(configureFunctionTimeout.Value);
        else
            config = config.WithFunctionTimeout();

        if (includeDetailedErrorsInChat.HasValue)
            config = config.WithErrorFormatting(includeDetailedErrorsInChat.Value);
        else
            config = config.WithErrorFormatting();

        return config;
    }

    /// <summary>Enables PII protection with the default strategies (redact email, block credit cards, mask SSNs and phone numbers).</summary>
    /// <param name="config">The definition.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithPIIProtection(this AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { Privacy = (config.Privacy ?? new PrivacyConfig()) with { PII = PIIProtectionPolicyFrom(new PIIMiddleware()) } };
        return config;
    }

    /// <summary>Enables PII protection with custom settings.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">
    /// Sets the PII options. Custom detectors are written as declarative patterns; an external detector becomes a
    /// process-local part of the definition.
    /// </param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithPIIProtection(this AgentConfig config, Action<PIIMiddleware> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        var middleware = new PIIMiddleware();
        configure(middleware);
        var privacy = (config.Privacy ?? new PrivacyConfig()) with { PII = PIIProtectionPolicyFrom(middleware) };
        if (middleware.ExternalDetector is { } detector)
            privacy = privacy with { ExternalPIIDetector = detector };
        return config with { Privacy = privacy };
    }

    /// <summary>Updates the harness collapsing settings.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">
    /// Receives the current <see cref="AgentConfig.Collapsing"/> and returns the settings to use, typically
    /// <c>c =&gt; c with { CollapseClientTools = true }</c>.
    /// </param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="configure"/> returned null.</exception>
    public static AgentConfig ConfigureHarnessCollapsing(this AgentConfig config, Func<CollapsingConfig, CollapsingConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        config = config with { Collapsing = configure(config.Collapsing) ?? throw new InvalidOperationException(
            "The ConfigureHarnessCollapsing callback returned null. Return the settings to use, such as c => c with { ... }.") };
        return config;
    }

    /// <summary>Disables harness collapsing, so every harness function is visible to the model.</summary>
    /// <param name="config">The definition.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithoutHarnessCollapsing(this AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { Collapsing = config.Collapsing with { Enabled = false } };
        return config;
    }

    private static CircuitBreakerPolicy CircuitBreakerPolicyFrom(CircuitBreakerMiddleware middleware) => new()
    {
        MaxConsecutiveCalls = middleware.MaxConsecutiveCalls,
        TerminationMessageTemplate = middleware.TerminationMessageTemplate
    };

    private static ConsecutiveErrorPolicy ConsecutiveErrorPolicyFrom(ErrorTrackingMiddleware middleware) => new()
    {
        MaxConsecutiveErrors = middleware.MaxConsecutiveErrors,
        TerminationMessageTemplate = middleware.TerminationMessageTemplate
    };

    private static TotalErrorPolicy TotalErrorPolicyFrom(TotalErrorThresholdMiddleware middleware) => new()
    {
        MaxTotalErrors = middleware.MaxTotalErrors,
        TerminationMessageTemplate = middleware.TerminationMessageTemplate
    };

    private static PIIProtectionPolicy PIIProtectionPolicyFrom(PIIMiddleware middleware) => new()
    {
        EmailStrategy = middleware.EmailStrategy,
        CreditCardStrategy = middleware.CreditCardStrategy,
        SSNStrategy = middleware.SSNStrategy,
        PhoneStrategy = middleware.PhoneStrategy,
        IPAddressStrategy = middleware.IPAddressStrategy,
        ApplyToInput = middleware.ApplyToInput,
        ApplyToOutput = middleware.ApplyToOutput,
        ApplyToToolResults = middleware.ApplyToToolResults,
        CustomDetectors = middleware.CustomDetectors.Select(static detector => new DeclarativePIIDetector
        {
            Name = detector.Name,
            Pattern = detector.Pattern.ToString(),
            Strategy = detector.Strategy,
            Replacement = detector.Replacement
        }).ToImmutableArray()
    };
}
