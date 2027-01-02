// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.Integration;
using HPD.Agent.Validation;
using HPD.Environment.Contracts;

namespace HPD.Agent.Evaluations.Batch;

/// <summary>What became of one run of a case. Every run has exactly one outcome, and the agent is blamed only for what it did.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<RunOutcome>))]
public enum RunOutcome
{
    /// <summary>The agent answered, and the evaluators judged it.</summary>
    Judged,

    /// <summary>The agent threw. It counts as not passed.</summary>
    AgentFailed,

    /// <summary>
    /// The sandbox, desktop or service the agent worked in ended during the run. An agent can cause that itself, by using up the memory for
    /// example, so it counts as not passed. It is run once more when the case has an agent of its own.
    /// </summary>
    EnvironmentLost,

    /// <summary>The definition or the environment's settings are wrong. It was not tested, and trying again would change nothing.</summary>
    ConfigurationError,

    /// <summary>The environment did not start, or the provider did not answer. It was not tested, and is tried again.</summary>
    InfrastructureError,
}

/// <summary>Why a run was not judged.</summary>
/// <param name="Code">
/// One of <see cref="EnvironmentErrorCodes"/>, a custom environment's own, or one of <see cref="RunProblemCodes"/>.
/// </param>
/// <param name="Message">What was thrown.</param>
public sealed record RunProblem(string Code, string Message)
{
    /// <summary>Decides whose fault <paramref name="error"/> is. The outermost environment error says so, if there is one.</summary>
    internal static (RunOutcome Outcome, RunProblem Problem) From(Exception error)
    {
        if (error is CaseTimeoutException late)
            return (late.ModelWasCalled ? RunOutcome.AgentFailed : RunOutcome.InfrastructureError, new(RunProblemCodes.CaseTimeout, late.Message));

        var (outcome, code) = Chain(error).OfType<AgentEnvironmentException>().FirstOrDefault() is { } environment
            ? (OutcomeOf(environment.Code), environment.Code)
            : Chain(error).Any(static inner => inner is ValidationException or AgentRunConfigurationException)
                ? (RunOutcome.ConfigurationError, RunProblemCodes.ConfigurationInvalid)
                : EvaluationExecutionHelpers.IsProviderUnavailable(error)
                    ? (RunOutcome.InfrastructureError, RunProblemCodes.ProviderUnavailable)
                    : (RunOutcome.AgentFailed, RunProblemCodes.AgentFailed);

        // The agent did not work yet, so nothing thrown there is its fault.
        if (error is EvalEnvironmentException && outcome is RunOutcome.AgentFailed or RunOutcome.EnvironmentLost)
            (outcome, code) = (RunOutcome.InfrastructureError, code == RunProblemCodes.AgentFailed ? RunProblemCodes.PrepareCaseFailed : code);
        return (outcome, new(code, error.Message));
    }

    private static RunOutcome OutcomeOf(string code) => code switch
    {
        EnvironmentErrorCodes.SettingsInvalid or EnvironmentErrorCodes.FeatureMissing or EnvironmentErrorCodes.PartMissing or
            EnvironmentErrorCodes.PartExists or EnvironmentErrorCodes.PartInUse or EnvironmentErrorCodes.PartDeclared => RunOutcome.ConfigurationError,
        EnvironmentErrorCodes.Lost => RunOutcome.EnvironmentLost,
        EnvironmentErrorCodes.EscapeNotAllowed or EnvironmentErrorCodes.CommandEnded => RunOutcome.AgentFailed,
        _ => RunOutcome.InfrastructureError,
    };

    private static IEnumerable<Exception> Chain(Exception error)
    {
        yield return error;
        foreach (var inner in error is AggregateException many ? many.InnerExceptions : error.InnerException is { } one ? [one] : (IEnumerable<Exception>)[])
            foreach (var found in Chain(inner))
                yield return found;
    }
}

/// <summary>A run took longer than <see cref="RunEvalsOptions.CaseTimeout"/>.</summary>
internal sealed class CaseTimeoutException(TimeSpan limit, bool modelWasCalled) : Exception(
    $"The run was not done within {limit}{(modelWasCalled ? "" : ", and the model was not called yet")}.")
{
    /// <summary>Before that the agent did nothing that could have taken the time.</summary>
    internal bool ModelWasCalled => modelWasCalled;
}

/// <summary>The codes of a <see cref="RunProblem"/> that do not come from an environment.</summary>
public static class RunProblemCodes
{
    /// <summary>The run of the agent threw.</summary>
    public const string AgentFailed = "agent_failed";

    /// <summary>The run took longer than <see cref="RunEvalsOptions.CaseTimeout"/>.</summary>
    public const string CaseTimeout = "case_timeout";

    /// <summary><see cref="RunEvalsOptions{TInput}.PrepareCase"/> threw.</summary>
    public const string PrepareCaseFailed = "prepare_case_failed";

    /// <summary>The agent's definition or the run's configuration is wrong.</summary>
    public const string ConfigurationInvalid = "configuration_invalid";

    /// <summary>The model provider refused for its load or did not answer.</summary>
    public const string ProviderUnavailable = "provider_unavailable";

    /// <summary>A stored turn does not say which agent answered it.</summary>
    public const string AgentUnknown = "agent_unknown";

    /// <summary>The run was judged, but its result could not be kept.</summary>
    public const string ResultNotStored = "result_not_stored";
}
