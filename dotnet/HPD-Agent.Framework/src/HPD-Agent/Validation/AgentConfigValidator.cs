using System;
using System.Collections.Generic;
using System.Linq;
using HPD.Agent.MCP;

namespace HPD.Agent.Validation;

/// <summary>
/// Validates AgentConfig objects and throws ValidationException if invalid.
/// </summary>
public static class AgentConfigValidator
{
    /// <summary>
    /// Validates the configuration and throws if invalid.
    /// </summary>
    public static void ValidateAndThrow(AgentConfig config)
        => ValidateAndThrow(config, hostLimits: null);

    /// <summary>
    /// Validates the configuration against optional host-owned limits and throws if invalid.
    /// </summary>
    public static void ValidateAndThrow(
        AgentConfig config,
        AgentConfigValidationLimits? hostLimits)
    {
        var errors = Validate(config, hostLimits);
        if (errors.Count > 0)
        {
            throw new ValidationException(errors);
        }
    }

    /// <summary>
    /// Validates the configuration against optional host-owned limits and a runtime's composition, and throws if invalid.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="hostLimits">The host-owned limits, or null.</param>
    /// <param name="composition">The runtime composition the definition's providers, harnesses, and middleware must come from.</param>
    /// <exception cref="ValidationException">The definition has errors; composition errors start with an <see cref="AgentCompositionErrorCodes"/> code.</exception>
    public static void ValidateAndThrow(
        AgentConfig config,
        AgentConfigValidationLimits? hostLimits,
        AgentRuntimeComposition composition)
        => ValidateAndThrow(config, hostLimits, composition, agentId: null);

    /// <summary>Like the public overload; the error names the agent, because a runtime has several.</summary>
    internal static void ValidateAndThrow(
        AgentConfig config, AgentConfigValidationLimits? hostLimits, AgentRuntimeComposition composition, string? agentId)
    {
        var errors = Validate(config, hostLimits, composition);
        if (errors.Count > 0)
            throw new ValidationException(errors, agentId);
    }

    /// <summary>
    /// Validates the configuration against optional host-owned limits, then against a runtime's composition: each
    /// <c>clients.{family}.provider.key</c> names a provider of the composition (by key or alias) that implements the
    /// family, unless the family has a process-local client; each <c>toolHarnesses[].name</c> is the exact activation
    /// identity of a harness of the composition and each of its <c>functions[]</c> something the harness declares; each
    /// <c>middlewares[].name</c> is a middleware of the composition.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="hostLimits">The host-owned limits, or null.</param>
    /// <param name="composition">The runtime composition to check against.</param>
    /// <returns>The shape errors, then the composition errors, which start with an <see cref="AgentCompositionErrorCodes"/> code.</returns>
    public static List<string> Validate(
        AgentConfig config,
        AgentConfigValidationLimits? hostLimits,
        AgentRuntimeComposition composition)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(composition);
        var errors = Validate(config, hostLimits);
        AgentCompositionChecks.Check(config, composition, errors);
        return errors;
    }

    /// <summary>
    /// Validates the configuration and returns a list of error messages.
    /// </summary>
    public static List<string> Validate(AgentConfig config)
        => Validate(config, hostLimits: null);

    /// <summary>
    /// Validates the configuration against optional host-owned limits.
    /// </summary>
    public static List<string> Validate(
        AgentConfig config,
        AgentConfigValidationLimits? hostLimits)
    {
        var errors = new List<string>();
        if (hostLimits is not null)
            ValidateHostLimits(hostLimits, errors);

        // Basic configuration validation
        ValidateName(config, hostLimits, errors);
        ValidateMaxAgenticIterations(config, hostLimits, errors);
        ValidateResilience(config, hostLimits, errors);
        ValidatePrivacy(config, hostLimits, errors);
        ValidatePermissions(config, errors);
        ValidateObservability(config, errors);
        ValidateCompaction(config, errors);
        if (config.Goals is { } goals) errors.AddRange(goals.Validate());
        ValidateOperations(config, errors);
        if (config.ToolOutputs is null)
            errors.Add("ToolOutputs is required.");
        else
            errors.AddRange(config.ToolOutputs.Validate("ToolOutputs"));
        if (config.Voice is { } voice)
            errors.AddRange(voice.Validate("Voice"));
        if (config.ToolInputs is null)
            errors.Add("ToolInputs is required.");
        else
            errors.AddRange(config.ToolInputs.Validate("ToolInputs"));
        if (config.ToolGraph is { } toolGraph)
        {
            errors.AddRange(toolGraph.Validate("ToolGraph"));
            if (toolGraph.FullSchema && string.Equals(config.Clients?.Chat?.Provider?.Key, "google-ai", StringComparison.OrdinalIgnoreCase))
                errors.Add("ToolGraph.FullSchema is true, but the google-ai provider cannot process the full plan schema (Gemini answers 500 \"schema is too complex to process\"). Set ToolGraph.FullSchema to false to use the minimal schema.");
            if (config.ToolOutputs?.ShowResultShape == false)
                errors.Add("ToolOutputs.ShowResultShape is false, but ToolGraph needs result shapes: a plan references fields of results before those tools run. Remove the setting or set it to true.");
        }
        ValidateMcp(config, errors);

        return errors;
    }

    private static void ValidateHostLimits(
        AgentConfigValidationLimits limits,
        List<string> errors)
    {
        if (limits.MaximumAgentNameLength is < 1)
            errors.Add("ValidationLimits.MaximumAgentNameLength must be positive.");
        if (limits.MaximumAgenticIterations is < 1)
            errors.Add("ValidationLimits.MaximumAgenticIterations must be positive.");
        if (limits.MaximumRetries is < 0)
            errors.Add("ValidationLimits.MaximumRetries must not be negative.");
        if (limits.MaximumConsecutiveCalls is < 1)
            errors.Add("ValidationLimits.MaximumConsecutiveCalls must be positive.");
        if (limits.MaximumConsecutiveErrors is < 1)
            errors.Add("ValidationLimits.MaximumConsecutiveErrors must be positive.");
        if (limits.MaximumTotalErrors is < 1)
            errors.Add("ValidationLimits.MaximumTotalErrors must be positive.");
    }

    private static void ValidateMcp(AgentConfig config, List<string> errors)
    {
        if (config.Mcp is null)
            return;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in config.Mcp.Servers)
        {
            try
            {
                server.Validate();
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                errors.Add($"{server.SourcePath ?? "mcp.servers"}: {exception.Message}");
            }
            if (!string.IsNullOrWhiteSpace(server.Name) && !names.Add(server.Name))
                errors.Add($"{server.SourcePath ?? "mcp.servers"}.name: Inline MCP server '{server.Name}' is declared more than once.");
        }

        foreach (var manifest in config.Mcp.Manifests)
        {
            if (string.IsNullOrWhiteSpace(manifest.Path))
                errors.Add($"{manifest.SourcePath ?? "mcp.manifests"}.path: An MCP manifest path is required.");
        }
    }

    private static void ValidateOperations(AgentConfig config, List<string> errors)
    {
        try
        {
            config.Shutdown.Validate();
            config.OperationRetention.Validate();
        }
        catch (ArgumentOutOfRangeException exception)
        {
            errors.Add(exception.Message);
        }
    }

    private static void ValidateName(
        AgentConfig config,
        AgentConfigValidationLimits? hostLimits,
        List<string> errors)
    {
        if (string.IsNullOrEmpty(config.Name))
        {
            errors.Add("Agent name must not be empty.");
        }
        else if (hostLimits?.MaximumAgentNameLength is { } nameLimit &&
                 config.Name.Length > nameLimit)
        {
            errors.Add($"Agent name exceeds host limit of {nameLimit} characters.");
        }
    }

    private static void ValidateMaxAgenticIterations(
        AgentConfig config,
        AgentConfigValidationLimits? hostLimits,
        List<string> errors)
    {
        if (config.MaxAgenticIterations <= 0)
            errors.Add("MaxFunctionCallTurns must be greater than zero.");
        else if (hostLimits?.MaximumAgenticIterations is { } iterationLimit &&
                 config.MaxAgenticIterations > iterationLimit)
            errors.Add($"MaxFunctionCallTurns exceeds host limit of {iterationLimit}.");
    }

    private static void ValidateResilience(
        AgentConfig config,
        AgentConfigValidationLimits? hostLimits,
        List<string> errors)
    {
        if (config.Resilience is not { } resilience)
            return;
        if (resilience.Retry is { } retry)
        {
            ValidateRetryPolicy(
                retry.ModelRetries,
                "resilience.retry.modelRetries",
                hostLimits?.MaximumRetries,
                errors);
            ValidateRetryPolicy(
                retry.FunctionRetries,
                "resilience.retry.functionRetries",
                hostLimits?.MaximumRetries,
                errors);
            ValidateRetryExclusions(retry.FunctionRetries.Exclude,
                "resilience.retry.functionRetries.exclude", errors);
        }
        if (resilience.CircuitBreaker is { } circuitBreaker)
        {
            if (circuitBreaker.MaxConsecutiveCalls < 1)
                errors.Add("resilience.circuitBreaker.maxConsecutiveCalls must be greater than zero.");
            else if (hostLimits?.MaximumConsecutiveCalls is { } callLimit &&
                     circuitBreaker.MaxConsecutiveCalls > callLimit)
                errors.Add($"resilience.circuitBreaker.maxConsecutiveCalls exceeds host limit of {callLimit}.");
        }
        if (resilience.ConsecutiveErrors is { } consecutive)
        {
            if (consecutive.MaxConsecutiveErrors < 1)
                errors.Add("resilience.consecutiveErrors.maxConsecutiveErrors must be greater than zero.");
            else if (hostLimits?.MaximumConsecutiveErrors is { } consecutiveLimit &&
                     consecutive.MaxConsecutiveErrors > consecutiveLimit)
                errors.Add($"resilience.consecutiveErrors.maxConsecutiveErrors exceeds host limit of {consecutiveLimit}.");
        }
        if (resilience.TotalErrors is { } total)
        {
            if (total.MaxTotalErrors < 1)
                errors.Add("resilience.totalErrors.maxTotalErrors must be greater than zero.");
            else if (hostLimits?.MaximumTotalErrors is { } totalLimit &&
                     total.MaxTotalErrors > totalLimit)
                errors.Add($"resilience.totalErrors.maxTotalErrors exceeds host limit of {totalLimit}.");
        }
        if (resilience.FunctionTimeout is { } timeout && timeout <= TimeSpan.Zero)
            errors.Add("resilience.functionTimeout must be positive.");
    }

    private static void ValidatePrivacy(
        AgentConfig config,
        AgentConfigValidationLimits? hostLimits,
        List<string> errors)
    {
        if (config.Privacy?.PII is not { } pii)
            return;
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < pii.CustomDetectors.Count; index++)
        {
            var detector = pii.CustomDetectors[index];
            var path = $"privacy.pii.customDetectors[{index}]";
            if (string.IsNullOrWhiteSpace(detector.Name))
                errors.Add($"{path}.name must not be empty.");
            else if (!names.Add(detector.Name))
                errors.Add($"{path}.name duplicates detector '{detector.Name}'.");
            if (string.IsNullOrWhiteSpace(detector.Pattern))
            {
                errors.Add($"{path}.pattern must not be empty.");
                continue;
            }
            try
            {
                _ = new System.Text.RegularExpressions.Regex(detector.Pattern);
            }
            catch (ArgumentException)
            {
                errors.Add($"{path}.pattern is not a valid regular expression.");
            }
        }
    }

    private static void ValidatePermissions(AgentConfig config, List<string> errors)
    {
        var permissionOverrides = config.Security.PermissionOverrides;
        var seen = new HashSet<Permissions.PermissionOverrideSelector>();
        for (var index = 0; index < permissionOverrides.Length; index++)
        {
            var path = $"security.permissionOverrides[{index}]";
            if (permissionOverrides[index]?.Selector is not { } selector)
            {
                errors.Add($"{path}.selector is required.");
                continue;
            }
            try
            {
                selector.Validate();
            }
            catch (ArgumentException exception)
            {
                errors.Add($"{path}.selector: {exception.Message}");
                continue;
            }
            if (!seen.Add(selector))
                errors.Add($"{path}.selector duplicates an earlier override.");
        }
    }

    private static void ValidateObservability(AgentConfig config, List<string> errors)
    {
        if (config.Observability?.Logging is not { } logging)
            return;
        if (logging.MaxStringLength < 0)
            errors.Add("observability.logging.maxStringLength must not be negative.");
        if (logging.MaxLoggedMessages < 0)
            errors.Add("observability.logging.maxLoggedMessages must not be negative.");
        if (logging.MessagePreviewLength < 0)
            errors.Add("observability.logging.messagePreviewLength must not be negative.");
    }

    private static void ValidateRetryPolicy(
        RetryPolicyConfig policy,
        string path,
        int? maximumRetries,
        List<string> errors)
    {
        if (policy.MaxRetries < 0)
            errors.Add($"{path}.MaxRetries must not be negative.");
        else if (maximumRetries is { } retryLimit && policy.MaxRetries > retryLimit)
            errors.Add($"{path}.MaxRetries exceeds host limit of {retryLimit}.");
        if (policy.RetryDelay < TimeSpan.Zero)
            errors.Add($"{path}.RetryDelay must not be negative.");
        if (policy.MaxRetryDelay < TimeSpan.Zero)
            errors.Add($"{path}.MaxRetryDelay must not be negative.");
        if (policy.BackoffMultiplier < 1)
            errors.Add($"{path}.BackoffMultiplier must be at least 1.");

        foreach (var (category, retries) in policy.MaxRetriesByCategory ?? [])
        {
            if (retries < 0)
                errors.Add($"{path}.MaxRetriesByCategory.{category} must not be negative.");
            else if (maximumRetries is { } retryLimit && retries > retryLimit)
                errors.Add($"{path}.MaxRetriesByCategory.{category} exceeds host limit of {retryLimit}.");
        }
    }

    private static void ValidateRetryExclusions(
        RetryExclusionConfig exclusions,
        string path,
        List<string> errors)
    {
        ValidateExactSelectors(exclusions.Harnesses, path + ".harnesses", errors);
        ValidateExactSelectors(exclusions.Functions, path + ".functions", errors);

        var actions = new HashSet<(string Function, string Action)>();
        for (var index = 0; index < exclusions.Actions.Count; index++)
        {
            var selector = exclusions.Actions[index];
            var actionPath = $"{path}.actions[{index}]";
            if (string.IsNullOrWhiteSpace(selector.Function))
                errors.Add($"{actionPath}.function must not be empty.");
            if (string.IsNullOrWhiteSpace(selector.Action))
                errors.Add($"{actionPath}.action must not be empty.");
            if (!string.IsNullOrWhiteSpace(selector.Function) &&
                !string.IsNullOrWhiteSpace(selector.Action) &&
                !actions.Add((selector.Function, selector.Action)))
            {
                errors.Add($"{actionPath} duplicates function '{selector.Function}' action '{selector.Action}'.");
            }
        }
    }

    private static void ValidateExactSelectors(
        IEnumerable<string> selectors,
        string path,
        List<string> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var selector in selectors)
        {
            if (string.IsNullOrWhiteSpace(selector))
                errors.Add($"{path} must not contain an empty selector.");
            else if (!seen.Add(selector))
                errors.Add($"{path} contains duplicate selector '{selector}'.");
        }
    }

    private static void ValidateCompaction(AgentConfig config, List<string> errors)
    {
        if (config.Compaction is null)
            return;

        if (config.Compaction.Automatic is { } automatic)
        {
            ValidateAutomaticCompactionPolicy(automatic, errors);
            ValidateCompactionSpecification(automatic.Compaction, errors);
        }
        if (config.Compaction.ForkCompaction is { } fork)
            ValidateCompactionSpecification(fork, errors);
    }

    private static void ValidateCompactionSpecification(CompactionSpecification specification, List<string> errors)
    {
        switch (specification.Point)
        {
            case CompactAtMessage { MessageId.Length: 0 }:
                errors.Add("CompactAtMessage.MessageId is required.");
                break;
            case CompactAtTurn { TurnId.Length: 0 }:
                errors.Add("CompactAtTurn.TurnId is required.");
                break;
        }

        switch (specification.Preservation)
        {
            case PreservePreviousTurns { Count: < 0 }:
                errors.Add("PreservePreviousTurns.Count must be zero or greater.");
                break;
            case PreservePreviousUserMessages { Limit: PreviousItemCountLimit { Count: < 0 } }:
                errors.Add("PreviousItemCountLimit.Count must be zero or greater.");
                break;
            case PreservePreviousUserMessages { Limit: PreviousTokenBudgetLimit { Tokens: < 0 } }:
                errors.Add("PreviousTokenBudgetLimit.Tokens must be zero or greater.");
                break;
        }
    }

    /// <summary>
    /// Validates an automatic policy. A percentage trigger or target resolves against the model's limits, which may be
    /// unknown for a model the run has not reached, so 059 requires an explicit absolute fallback up front.
    /// </summary>
    internal static void ValidateAutomaticCompactionPolicy(AutomaticCompactionPolicy automatic, List<string> errors)
    {
        ValidateCompactionTrigger(automatic.Trigger, errors);
        if (automatic.WhenLimitsUnknown is { } fallback)
        {
            if (fallback is ContextPercentageCompactionTrigger)
                errors.Add("AutomaticCompactionPolicy.WhenLimitsUnknown must be a turn-count or input-token trigger, not a percentage.");
            else
                ValidateCompactionTrigger(fallback, errors);
        }

        var percentageTarget = false;
        switch (automatic.Target)
        {
            case null:
                break;
            case ContextPercentageCompactionTarget { Percentage: <= 0 or >= 1 or double.NaN }:
                errors.Add("ContextPercentageCompactionTarget requires a percentage between zero and one.");
                percentageTarget = true;
                break;
            case ContextPercentageCompactionTarget target:
                percentageTarget = true;
                if (automatic.Trigger is ContextPercentageCompactionTrigger trigger && target.Percentage >= trigger.Percentage)
                    errors.Add("ContextPercentageCompactionTarget must be below the percentage trigger.");
                break;
            default:
                errors.Add("AutomaticCompactionPolicy.Target is an unknown target.");
                break;
        }

        if ((automatic.Trigger is ContextPercentageCompactionTrigger || percentageTarget) &&
            automatic.WhenLimitsUnknown is null)
            errors.Add("compaction_limits_fallback_required: AutomaticCompactionPolicy.WhenLimitsUnknown must be set " +
                "(a turn-count or input-token trigger) when the trigger or target is a percentage, because a model's limits can be unknown.");
    }

    private static void ValidateCompactionTrigger(CompactionTrigger trigger, List<string> errors)
    {
        switch (trigger)
        {
            case TurnCountCompactionTrigger { Turns: <= 0 }:
                errors.Add("TurnCountCompactionTrigger.Turns must be greater than zero.");
                break;
            case InputTokenCompactionTrigger { InputTokens: <= 0 }:
                errors.Add("InputTokenCompactionTrigger.InputTokens must be greater than zero.");
                break;
            case ContextPercentageCompactionTrigger { Percentage: <= 0 or >= 1 or double.NaN }:
                errors.Add("ContextPercentageCompactionTrigger requires a percentage between zero and one.");
                break;
        }
    }

}

/// <summary>
/// Exception thrown when validation fails.
/// </summary>
public class ValidationException : Exception
{
    public IReadOnlyList<string> Errors { get; }

    public ValidationException(IReadOnlyList<string> errors)
        : this(errors, null)
    {
    }

    internal ValidationException(IReadOnlyList<string> errors, string? agentId)
        : base(FormatMessage(errors, agentId))
    {
        Errors = errors;
    }

    private static string FormatMessage(IReadOnlyList<string> errors, string? agentId)
    {
        return $"Validation{(agentId is null ? "" : $" of agent '{agentId}'")} failed with {errors.Count} error(s):{System.Environment.NewLine}" +
               string.Join(System.Environment.NewLine, errors.Select(e => $"  - {e}"));
    }
}
