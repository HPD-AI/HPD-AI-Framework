using HPD.Environment.Contracts;

namespace HPD.Agent.Validation;

/// <summary>
/// Implemented by the settings of a harness that name something in the runtime's environment, so that a wrong name is refused when the agent is
/// added and not when a tool runs.
/// </summary>
public interface IChecksEnvironment
{
    /// <summary>What these settings ask for that the agent will not find, each as a sentence that starts with the setting.</summary>
    IEnumerable<string> FindConflicts(EnvironmentSettings agent, EnvironmentFeatures environment);
}
